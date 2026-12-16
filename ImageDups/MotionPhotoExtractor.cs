using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ImageDups
{
    internal sealed class MotionPhotoExtractionProgress
    {
        public int Completed { get; private set; }
        public int Total { get; private set; }
        public string CurrentFileName { get; private set; }

        public MotionPhotoExtractionProgress(int completed, int total, string currentFileName)
        {
            Completed = completed;
            Total = total;
            CurrentFileName = currentFileName;
        }
    }

    internal sealed class MotionPhotoExtractionResult
    {
        public int TotalFiles { get; private set; }
        public int Extracted { get; private set; }
        public int Skipped { get; private set; }
        public int Failed { get; private set; }
        public List<string> Failures { get; private set; }

        public MotionPhotoExtractionResult(
            int totalFiles,
            int extracted,
            int skipped,
            int failed,
            IEnumerable<string> failures)
        {
            TotalFiles = totalFiles;
            Extracted = extracted;
            Skipped = skipped;
            Failed = failed;
            Failures = failures.ToList();
        }
    }

    internal static class MotionPhotoExtractor
    {
        private static readonly string[] CandidateSuffixes = { ".mp", ".mp.jpg", ".mp.jpeg" };

        private static readonly HashSet<string> KnownMp4TopLevelBoxes = new HashSet<string>(StringComparer.Ordinal)
        {
            "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "udta", "pdin", "moof", "mfra"
        };

        private static readonly Regex MicroVideoOffsetPattern = new Regex(
            @"MicroVideoOffset\s*=\s*[""'](\d+)[""']|<[^:>]*:MicroVideoOffset>(\d+)</[^:>]*:MicroVideoOffset>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static MotionPhotoExtractionResult ExtractAll(
            string sourceFolder,
            IProgress<MotionPhotoExtractionProgress> progress,
            Action<string> logInfo,
            Action<string, Exception> logError)
        {
            string sourceRoot = Path.GetFullPath(sourceFolder);
            List<string> files = Directory
                .EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
                .Where(IsMotionPhotoCandidate)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int total = files.Count;
            if (total == 0)
            {
                return new MotionPhotoExtractionResult(0, 0, 0, 0, Enumerable.Empty<string>());
            }

            int extracted = 0;
            int skipped = 0;
            int failed = 0;
            var failures = new List<string>();

            for (int i = 0; i < total; i++)
            {
                string motionPhoto = files[i];
                progress?.Report(new MotionPhotoExtractionProgress(i, total, Path.GetFileName(motionPhoto)));

                string mp4File = Path.ChangeExtension(motionPhoto, ".mp4");
                if (File.Exists(mp4File))
                {
                    logInfo?.Invoke("Skipped (MP4 already exists): " + mp4File);
                    skipped++;
                    continue;
                }

                try
                {
                    ExtractSingleVideo(motionPhoto, mp4File);
                    logInfo?.Invoke("Extracted Motion Photo MP4: " + mp4File);
                    extracted++;
                }
                catch (Exception ex)
                {
                    TryDeletePartialFile(mp4File);
                    failed++;
                    failures.Add(motionPhoto + ": " + ex.Message);
                    logError?.Invoke("Failed to extract Motion Photo video from " + motionPhoto + ".", ex);
                }
            }

            progress?.Report(new MotionPhotoExtractionProgress(total, total, string.Empty));
            return new MotionPhotoExtractionResult(total, extracted, skipped, failed, failures);
        }

        private static bool IsMotionPhotoCandidate(string path)
        {
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName))
            {
                return false;
            }

            foreach (string suffix in CandidateSuffixes)
            {
                if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ExtractSingleVideo(string motionPhotoPath, string mp4Path)
        {
            using (var input = new FileStream(motionPhotoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long videoStart;
                long videoLength;
                if (!TryLocateEmbeddedMp4(input, out videoStart, out videoLength))
                {
                    throw new InvalidDataException("No embedded MP4 video was found.");
                }

                using (var output = new FileStream(mp4Path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    CopyRange(input, output, videoStart, videoLength);
                }
            }
        }

        private static bool TryLocateEmbeddedMp4(Stream stream, out long videoStart, out long videoLength)
        {
            videoStart = 0;
            videoLength = 0;

            long jpegEnd;
            List<string> xmpBlocks = ReadJpegXmpBlocks(stream, out jpegEnd);
            foreach (string xmp in xmpBlocks)
            {
                if (TryFindOffsetFromXmp(stream, xmp, out videoStart, out videoLength))
                {
                    return true;
                }
            }

            if (jpegEnd > 0 && jpegEnd + 12 <= stream.Length && ValidateMp4BoxChain(stream, jpegEnd, stream.Length))
            {
                videoStart = jpegEnd;
                videoLength = stream.Length - jpegEnd;
                return true;
            }

            long scanStart = jpegEnd > 0 ? jpegEnd : 0;
            return TryScanForTrailingMp4(stream, scanStart, out videoStart, out videoLength);
        }

        private static List<string> ReadJpegXmpBlocks(Stream stream, out long jpegEndOffset)
        {
            var xmpBlocks = new List<string>();
            jpegEndOffset = -1;

            if (stream.Length < 4)
            {
                return xmpBlocks;
            }

            stream.Position = 0;
            if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
            {
                return xmpBlocks;
            }

            while (stream.Position < stream.Length - 1)
            {
                int b = stream.ReadByte();
                if (b != 0xFF)
                {
                    break;
                }

                int marker = stream.ReadByte();
                while (marker == 0xFF)
                {
                    marker = stream.ReadByte();
                }

                if (marker < 0)
                {
                    break;
                }

                if (marker == 0xD9)
                {
                    jpegEndOffset = stream.Position;
                    break;
                }

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                if (marker == 0xDA)
                {
                    jpegEndOffset = FindJpegEndOfImageAfterSos(stream);
                    break;
                }

                ushort segmentLength;
                if (!TryReadUInt16BigEndian(stream, out segmentLength) || segmentLength < 2)
                {
                    break;
                }

                long dataStart = stream.Position;
                long dataLength = segmentLength - 2;
                long nextSegment = dataStart + dataLength;
                if (nextSegment > stream.Length)
                {
                    break;
                }

                if (marker == 0xE1 && dataLength > 29 && dataLength <= 524288)
                {
                    byte[] header = new byte[29];
                    if (ReadExact(stream, header, 0, 29)
                        && Encoding.ASCII.GetString(header) == "http://ns.adobe.com/xap/1.0/\0")
                    {
                        byte[] xmpBytes = new byte[dataLength - 29];
                        if (ReadExact(stream, xmpBytes, 0, xmpBytes.Length))
                        {
                            xmpBlocks.Add(Encoding.UTF8.GetString(xmpBytes));
                        }
                    }
                }

                stream.Position = nextSegment;
            }

            return xmpBlocks;
        }

        private static long FindJpegEndOfImageAfterSos(Stream stream)
        {
            byte[] buffer = new byte[65536];
            bool prevWasFf = false;
            long baseOffset = stream.Position;
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    byte current = buffer[i];
                    if (prevWasFf)
                    {
                        if (current == 0xD9)
                        {
                            return baseOffset + i + 1;
                        }

                        if (current == 0xFF)
                        {
                            continue;
                        }

                        prevWasFf = false;
                    }
                    else if (current == 0xFF)
                    {
                        prevWasFf = true;
                    }
                }

                baseOffset += read;
            }

            return -1;
        }

        private static bool TryFindOffsetFromXmp(
            Stream stream,
            string xmp,
            out long videoStart,
            out long videoLength)
        {
            videoStart = 0;
            videoLength = 0;

            if (TryFindMotionPhotoV2Offset(xmp, stream.Length, out videoStart, out videoLength)
                && IsValidFtypHeader(stream, videoStart))
            {
                return true;
            }

            Match v1Match = MicroVideoOffsetPattern.Match(xmp);
            if (v1Match.Success)
            {
                string rawOffset = v1Match.Groups[1].Success
                    ? v1Match.Groups[1].Value
                    : v1Match.Groups[2].Value;
                long offsetFromEnd;
                if (long.TryParse(rawOffset, NumberStyles.None, CultureInfo.InvariantCulture, out offsetFromEnd)
                    && offsetFromEnd >= 12
                    && offsetFromEnd < stream.Length)
                {
                    long candidateStart = stream.Length - offsetFromEnd;
                    if (IsValidFtypHeader(stream, candidateStart))
                    {
                        videoStart = candidateStart;
                        videoLength = offsetFromEnd;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryFindMotionPhotoV2Offset(
            string xmp,
            long fileLength,
            out long videoStart,
            out long videoLength)
        {
            videoStart = 0;
            videoLength = 0;

            try
            {
                int xmlStart = xmp.IndexOf('<');
                int xmlEnd = xmp.LastIndexOf('>');
                if (xmlStart < 0 || xmlEnd <= xmlStart)
                {
                    return false;
                }

                XDocument doc = XDocument.Parse(xmp.Substring(xmlStart, xmlEnd - xmlStart + 1));
                var items = new List<ContainerItemInfo>();
                foreach (XElement element in doc.Descendants())
                {
                    if (!string.Equals(element.Name.LocalName, "Item", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string semantic = GetItemProperty(element, "Semantic");
                    string mime = GetItemProperty(element, "Mime");
                    string lengthText = GetItemProperty(element, "Length");
                    long length = 0;
                    long.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out length);
                    items.Add(new ContainerItemInfo(semantic, mime, length));
                }

                int videoIndex = items.FindIndex(item =>
                    string.Equals(item.Semantic, "MotionPhoto", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Mime, "video/mp4", StringComparison.OrdinalIgnoreCase));
                if (videoIndex < 0 || items[videoIndex].Length < 12)
                {
                    return false;
                }

                long trailingBytesAfterVideo = 0;
                for (int i = videoIndex + 1; i < items.Count; i++)
                {
                    trailingBytesAfterVideo += items[i].Length;
                }

                long candidateLength = items[videoIndex].Length;
                long candidateStart = fileLength - candidateLength - trailingBytesAfterVideo;
                if (candidateStart <= 0 || candidateStart + candidateLength > fileLength)
                {
                    return false;
                }

                videoStart = candidateStart;
                videoLength = candidateLength;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string GetItemProperty(XElement element, string localName)
        {
            XAttribute attr = element.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, localName, StringComparison.Ordinal));
            if (attr != null)
            {
                return attr.Value;
            }

            XElement child = element.Elements()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.Ordinal));
            return child != null ? child.Value : null;
        }

        private static bool TryScanForTrailingMp4(
            Stream stream,
            long scanStart,
            out long videoStart,
            out long videoLength)
        {
            videoStart = 0;
            videoLength = 0;

            if (scanStart < 0)
            {
                scanStart = 0;
            }

            const int overlap = 8;
            byte[] buffer = new byte[65536 + overlap];
            stream.Position = scanStart;
            int carry = 0;
            long currentOffset = scanStart;

            while (true)
            {
                int read = stream.Read(buffer, carry, buffer.Length - carry);
                if (read <= 0)
                {
                    break;
                }

                int available = carry + read;
                for (int i = 4; i <= available - 4; i++)
                {
                    if (buffer[i] == 'f' && buffer[i + 1] == 't' && buffer[i + 2] == 'y' && buffer[i + 3] == 'p')
                    {
                        long candidateStart = currentOffset - carry + i - 4;
                        long savedPosition = stream.Position;
                        if (ValidateMp4BoxChain(stream, candidateStart, stream.Length))
                        {
                            videoStart = candidateStart;
                            videoLength = stream.Length - candidateStart;
                            return true;
                        }

                        stream.Position = savedPosition;
                    }
                }

                currentOffset += read;
                carry = Math.Min(overlap, available);
                Buffer.BlockCopy(buffer, available - carry, buffer, 0, carry);
            }

            return false;
        }

        private static bool IsValidFtypHeader(Stream stream, long offset)
        {
            if (offset < 0 || offset + 12 > stream.Length)
            {
                return false;
            }

            stream.Position = offset;
            byte[] header = new byte[8];
            if (!ReadExact(stream, header, 0, 8))
            {
                return false;
            }

            uint boxSize = ReadUInt32BigEndian(header, 0);
            return boxSize >= 12
                && boxSize <= 512
                && offset + boxSize <= stream.Length
                && header[4] == 'f' && header[5] == 't' && header[6] == 'y' && header[7] == 'p';
        }

        private static bool ValidateMp4BoxChain(Stream stream, long startOffset, long endOffset)
        {
            if (!IsValidFtypHeader(stream, startOffset))
            {
                return false;
            }

            long pos = startOffset;
            int boxCount = 0;
            bool sawMoov = false;
            byte[] header = new byte[16];

            while (pos + 8 <= endOffset && boxCount < 256)
            {
                stream.Position = pos;
                if (!ReadExact(stream, header, 0, 8))
                {
                    return false;
                }

                uint size32 = ReadUInt32BigEndian(header, 0);
                string boxType = Encoding.ASCII.GetString(header, 4, 4);
                if (!KnownMp4TopLevelBoxes.Contains(boxType))
                {
                    return false;
                }

                if (boxType == "moov")
                {
                    sawMoov = true;
                }

                long boxSize;
                if (size32 == 1)
                {
                    if (pos + 16 > endOffset || !ReadExact(stream, header, 8, 8))
                    {
                        return false;
                    }

                    ulong size64 = ReadUInt64BigEndian(header, 8);
                    if (size64 < 16 || size64 > (ulong)(endOffset - pos))
                    {
                        return false;
                    }

                    boxSize = (long)size64;
                }
                else if (size32 == 0)
                {
                    pos = endOffset;
                    boxCount++;
                    break;
                }
                else
                {
                    if (size32 < 8 || size32 > endOffset - pos)
                    {
                        return false;
                    }

                    boxSize = size32;
                }

                pos += boxSize;
                boxCount++;
            }

            return pos == endOffset && boxCount >= 2 && sawMoov;
        }

        private static void CopyRange(Stream source, Stream destination, long offset, long length)
        {
            source.Position = offset;
            byte[] buffer = new byte[65536];
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of file while extracting embedded MP4 video.");
                }

                destination.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        private static bool TryReadUInt16BigEndian(Stream stream, out ushort value)
        {
            value = 0;
            byte[] buffer = new byte[2];
            if (!ReadExact(stream, buffer, 0, 2))
            {
                return false;
            }

            value = (ushort)((buffer[0] << 8) | buffer[1]);
            return true;
        }

        private static uint ReadUInt32BigEndian(byte[] buffer, int offset)
        {
            return (uint)((buffer[offset] << 24)
                | (buffer[offset + 1] << 16)
                | (buffer[offset + 2] << 8)
                | buffer[offset + 3]);
        }

        private static ulong ReadUInt64BigEndian(byte[] buffer, int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
            {
                value = (value << 8) | buffer[offset + i];
            }

            return value;
        }

        private static bool ReadExact(Stream stream, byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read <= 0)
                {
                    return false;
                }

                totalRead += read;
            }

            return true;
        }

        private static void TryDeletePartialFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort cleanup of incomplete output file.
            }
        }

        private sealed class ContainerItemInfo
        {
            public string Semantic { get; private set; }
            public string Mime { get; private set; }
            public long Length { get; private set; }

            public ContainerItemInfo(string semantic, string mime, long length)
            {
                Semantic = semantic;
                Mime = mime;
                Length = length;
            }
        }
    }
}
