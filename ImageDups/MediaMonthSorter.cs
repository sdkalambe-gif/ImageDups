using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace ImageDups
{
    internal sealed class SortMediaProgress
    {
        public int Completed { get; private set; }
        public int Total { get; private set; }
        public string CurrentFileName { get; private set; }

        public SortMediaProgress(int completed, int total, string currentFileName)
        {
            Completed = completed;
            Total = total;
            CurrentFileName = currentFileName;
        }
    }

    internal sealed class SortMediaResult
    {
        public int TotalFiles { get; private set; }
        public int Moved { get; private set; }
        public int AlreadyOrganized { get; private set; }
        public int Failed { get; private set; }
        public int FallbackDateCount { get; private set; }
        public List<string> Failures { get; private set; }

        public SortMediaResult(
            int totalFiles,
            int moved,
            int alreadyOrganized,
            int failed,
            int fallbackDateCount,
            IEnumerable<string> failures)
        {
            TotalFiles = totalFiles;
            Moved = moved;
            AlreadyOrganized = alreadyOrganized;
            Failed = failed;
            FallbackDateCount = fallbackDateCount;
            Failures = failures.ToList();
        }
    }

    internal static class MediaMonthSorter
    {
        private static readonly HashSet<string> MediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".3g2", ".3gp", ".arw", ".asf", ".avi", ".avif", ".bmp", ".cr2",
            ".cr3", ".dng", ".divx", ".f4v", ".flv", ".gif", ".heic", ".heif",
            ".icns", ".ico", ".j2k", ".jfif", ".jpe", ".jpeg", ".jp2", ".jpg",
            ".jxl", ".m2ts", ".m2v", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg",
            ".mpg", ".mts", ".mxf", ".nef", ".ogv", ".orf", ".png", ".raf",
            ".rm", ".rmvb", ".rw2", ".tif", ".tiff", ".ts", ".vob", ".webm",
            ".webp", ".wmv"
        };

        private static readonly string[] MonthNames =
        {
            "Jan", "Feb", "Mar", "Apr", "May", "Jun",
            "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
        };

        private static readonly Regex ExifDatePattern = new Regex(
            @"^\s*(\d{4})[:\-](\d{2})[:\-](\d{2})",
            RegexOptions.Compiled);

        private static readonly Regex XmpDatePattern = new Regex(
            @"(?:DateTimeOriginal|MediaCreateDate|TrackCreateDate|CreateDate|DateCreated)[""'\s>:=]+(\d{4}[:\-]\d{2}[:\-]\d{2})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly DateTime QuickTimeEpochUtc = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static readonly byte[] CanonCr3Uuid =
        {
            0x85, 0xC0, 0xB6, 0x87, 0x82, 0x0F, 0x11, 0xE0,
            0x81, 0x11, 0xF4, 0xCE, 0x46, 0x2B, 0x6A, 0x48
        };

        public static SortMediaResult OrganizeByMonth(
            string sourceFolder,
            IProgress<SortMediaProgress> progress,
            Action<string> logInfo,
            Action<string, Exception> logError)
        {
            string sourceRoot = Path.GetFullPath(sourceFolder);
            List<string> files = Directory
                .EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
                .Where(path => MediaExtensions.Contains(Path.GetExtension(path)))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int total = files.Count;
            if (total == 0)
            {
                return new SortMediaResult(0, 0, 0, 0, 0, Enumerable.Empty<string>());
            }

            int moved = 0;
            int alreadyOrganized = 0;
            int failed = 0;
            int fallbackDateCount = 0;
            var failures = new List<string>();

            for (int i = 0; i < total; i++)
            {
                string mediaFile = files[i];
                progress?.Report(new SortMediaProgress(i, total, Path.GetFileName(mediaFile)));

                DateTime date;
                if (!TryGetCaptureDate(mediaFile, out date))
                {
                    try
                    {
                        date = File.GetLastWriteTime(mediaFile);
                        fallbackDateCount++;
                        logInfo?.Invoke("No capture date; using last-modified date for: " + mediaFile);
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        failures.Add(mediaFile + ": " + ex.Message);
                        logError?.Invoke("Could not get a date for " + mediaFile + ".", ex);
                        continue;
                    }
                }

                string monthFolderName = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} {1:0000}",
                    MonthNames[date.Month - 1],
                    date.Year);
                string monthFolder = Path.Combine(sourceRoot, monthFolderName);
                string fileName = Path.GetFileName(mediaFile);
                string targetPath = Path.Combine(monthFolder, fileName);

                if (string.Equals(
                    Path.GetFullPath(targetPath),
                    Path.GetFullPath(mediaFile),
                    StringComparison.OrdinalIgnoreCase))
                {
                    alreadyOrganized++;
                    continue;
                }

                targetPath = GetUniqueTargetPath(monthFolder, fileName);

                try
                {
                    Directory.CreateDirectory(monthFolder);
                    File.Move(mediaFile, targetPath);
                    moved++;
                }
                catch (Exception ex)
                {
                    failed++;
                    failures.Add(mediaFile + ": " + ex.Message);
                    logError?.Invoke("Could not move " + mediaFile + ".", ex);
                }
            }

            progress?.Report(new SortMediaProgress(total, total, string.Empty));
            return new SortMediaResult(total, moved, alreadyOrganized, failed, fallbackDateCount, failures);
        }

        private static string GetUniqueTargetPath(string targetFolder, string fileName)
        {
            string targetPath = Path.Combine(targetFolder, fileName);
            if (!File.Exists(targetPath))
            {
                return targetPath;
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);
            int number = 1;
            while (File.Exists(targetPath))
            {
                targetPath = Path.Combine(targetFolder, string.Format(CultureInfo.InvariantCulture, "{0} ({1}){2}", stem, number, extension));
                number++;
            }

            return targetPath;
        }

        private static bool TryGetCaptureDate(string path, out DateTime captureDate)
        {
            if (TryReadMetadataDateFromBytes(path, out captureDate))
            {
                return true;
            }

            if (TryReadWicDate(path, out captureDate))
            {
                return true;
            }

            if (TryReadShellPropertyDate(path, out captureDate))
            {
                return true;
            }

            captureDate = default(DateTime);
            return false;
        }

        private static bool TryReadMetadataDateFromBytes(string path, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    switch (extension)
                    {
                        case ".jpg":
                        case ".jpeg":
                        case ".jpe":
                        case ".jfif":
                            return TryReadJpegDate(stream, 0, out captureDate);

                        case ".tif":
                        case ".tiff":
                        case ".nef":
                        case ".cr2":
                        case ".dng":
                        case ".arw":
                        case ".orf":
                        case ".rw2":
                            return TryReadTiffDate(stream, 0, out captureDate);

                        case ".raf":
                            return TryReadRafDate(stream, out captureDate);

                        case ".png":
                            return TryReadPngDate(stream, out captureDate);

                        case ".webp":
                            return TryReadWebpDate(stream, out captureDate);

                        case ".mp4":
                        case ".mov":
                        case ".m4v":
                        case ".3gp":
                        case ".3g2":
                        case ".heic":
                        case ".heif":
                        case ".avif":
                        case ".cr3":
                            return TryReadIsoBmffDate(stream, out captureDate);

                        default:
                            return false;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadRafDate(Stream stream, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            if (stream.Length < 92)
            {
                return false;
            }

            byte[] header = ReadBytes(stream, 0, 16);
            if (header == null || !Encoding.ASCII.GetString(header).StartsWith("FUJIFILMCCD-RAW", StringComparison.Ordinal))
            {
                return false;
            }

            uint jpegOffset;
            if (!TryReadUInt32(stream, 84, false, out jpegOffset) || jpegOffset >= stream.Length)
            {
                return false;
            }

            return TryReadJpegDate(stream, jpegOffset, out captureDate);
        }

        private static bool TryReadJpegDate(Stream stream, long jpegStart, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            if (jpegStart < 0 || jpegStart + 2 > stream.Length)
            {
                return false;
            }

            stream.Position = jpegStart;
            if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
            {
                return false;
            }

            DateTime? xmpFallback = null;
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

                if (marker < 0 || marker == 0xD9 || marker == 0xDA)
                {
                    break;
                }

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    continue;
                }

                ushort segmentLength;
                if (!TryReadUInt16(stream, stream.Position, false, out segmentLength) || segmentLength < 2)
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

                if (marker == 0xE1)
                {
                    if (dataLength >= 6)
                    {
                        byte[] sig = ReadBytes(stream, dataStart, 6);
                        if (sig != null && sig[0] == 'E' && sig[1] == 'x' && sig[2] == 'i' && sig[3] == 'f' && sig[4] == 0 && sig[5] == 0)
                        {
                            if (TryReadTiffDate(stream, dataStart + 6, out captureDate))
                            {
                                return true;
                            }
                        }
                    }

                    if (!xmpFallback.HasValue && dataLength > 29 && dataLength <= 262144)
                    {
                        byte[] xmpHeader = ReadBytes(stream, dataStart, 29);
                        if (xmpHeader != null && Encoding.ASCII.GetString(xmpHeader) == "http://ns.adobe.com/xap/1.0/\0")
                        {
                            byte[] xmpData = ReadBytes(stream, dataStart + 29, (int)(dataLength - 29));
                            DateTime parsedXmp;
                            if (xmpData != null && TryParseXmpDate(Encoding.UTF8.GetString(xmpData), out parsedXmp))
                            {
                                xmpFallback = parsedXmp;
                            }
                        }
                    }
                }

                stream.Position = nextSegment;
            }

            if (xmpFallback.HasValue)
            {
                captureDate = xmpFallback.Value;
                return true;
            }

            return false;
        }

        private static bool TryReadPngDate(Stream stream, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            byte[] signature = ReadBytes(stream, 0, 8);
            if (signature == null
                || signature[0] != 0x89 || signature[1] != 0x50 || signature[2] != 0x4E || signature[3] != 0x47
                || signature[4] != 0x0D || signature[5] != 0x0A || signature[6] != 0x1A || signature[7] != 0x0A)
            {
                return false;
            }

            DateTime? xmpFallback = null;
            long pos = 8;
            while (pos + 12 <= stream.Length)
            {
                uint length;
                if (!TryReadUInt32(stream, pos, false, out length))
                {
                    break;
                }

                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (typeBytes == null)
                {
                    break;
                }

                string chunkType = Encoding.ASCII.GetString(typeBytes);
                long dataStart = pos + 8;
                long nextChunk = dataStart + length + 4;
                if (nextChunk > stream.Length)
                {
                    break;
                }

                if (chunkType == "eXIf" && length >= 8)
                {
                    if (TryReadTiffDate(stream, dataStart, out captureDate))
                    {
                        return true;
                    }
                }
                else if ((chunkType == "tEXt" || chunkType == "iTXt") && !xmpFallback.HasValue && length <= 262144)
                {
                    byte[] textBytes = ReadBytes(stream, dataStart, (int)length);
                    if (textBytes != null)
                    {
                        string text = Encoding.UTF8.GetString(textBytes);
                        DateTime parsed;
                        if (TryParseXmpDate(text, out parsed))
                        {
                            xmpFallback = parsed;
                        }
                    }
                }
                else if (chunkType == "IEND")
                {
                    break;
                }

                pos = nextChunk;
            }

            if (xmpFallback.HasValue)
            {
                captureDate = xmpFallback.Value;
                return true;
            }

            return false;
        }

        private static bool TryReadWebpDate(Stream stream, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            byte[] riff = ReadBytes(stream, 0, 12);
            if (riff == null
                || Encoding.ASCII.GetString(riff, 0, 4) != "RIFF"
                || Encoding.ASCII.GetString(riff, 8, 4) != "WEBP")
            {
                return false;
            }

            DateTime? xmpFallback = null;
            long pos = 12;
            while (pos + 8 <= stream.Length)
            {
                byte[] chunkHeader = ReadBytes(stream, pos, 4);
                uint chunkSize;
                if (chunkHeader == null || !TryReadUInt32(stream, pos + 4, true, out chunkSize))
                {
                    break;
                }

                string fourCc = Encoding.ASCII.GetString(chunkHeader);
                long dataStart = pos + 8;
                long paddedSize = chunkSize + (chunkSize & 1);
                long nextPos = dataStart + paddedSize;
                if (nextPos > stream.Length)
                {
                    break;
                }

                if (fourCc == "EXIF" && chunkSize >= 8)
                {
                    long tiffStart = dataStart;
                    byte[] prefix = ReadBytes(stream, dataStart, 6);
                    if (prefix != null && prefix[0] == 'E' && prefix[1] == 'x' && prefix[2] == 'i' && prefix[3] == 'f' && prefix[4] == 0 && prefix[5] == 0)
                    {
                        tiffStart += 6;
                    }

                    if (TryReadTiffDate(stream, tiffStart, out captureDate))
                    {
                        return true;
                    }
                }
                else if (fourCc == "XMP " && !xmpFallback.HasValue && chunkSize <= 262144)
                {
                    byte[] xmpBytes = ReadBytes(stream, dataStart, (int)chunkSize);
                    DateTime parsed;
                    if (xmpBytes != null && TryParseXmpDate(Encoding.UTF8.GetString(xmpBytes), out parsed))
                    {
                        xmpFallback = parsed;
                    }
                }

                pos = nextPos;
            }

            if (xmpFallback.HasValue)
            {
                captureDate = xmpFallback.Value;
                return true;
            }

            return false;
        }

        private static bool TryReadTiffDate(Stream stream, long tiffStart, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            if (tiffStart < 0 || tiffStart + 8 > stream.Length)
            {
                return false;
            }

            byte[] header = ReadBytes(stream, tiffStart, 8);
            if (header == null)
            {
                return false;
            }

            bool isLittleEndian;
            if (header[0] == 'I' && header[1] == 'I')
            {
                isLittleEndian = true;
            }
            else if (header[0] == 'M' && header[1] == 'M')
            {
                isLittleEndian = false;
            }
            else
            {
                return false;
            }

            ushort magic = ReadUInt16FromBuffer(header, 2, isLittleEndian);
            if (magic != 42)
            {
                return false;
            }

            uint ifd0Offset = ReadUInt32FromBuffer(header, 4, isLittleEndian);
            var visitedIfds = new HashSet<long>();
            DateTime? bestDate = null;
            int bestPriority = int.MaxValue;
            ReadIfdDateTags(stream, tiffStart, ifd0Offset, isLittleEndian, visitedIfds, ref bestDate, ref bestPriority);

            if (bestDate.HasValue)
            {
                captureDate = bestDate.Value;
                return true;
            }

            return false;
        }

        private static void ReadIfdDateTags(
            Stream stream,
            long tiffStart,
            long relativeIfdOffset,
            bool isLittleEndian,
            HashSet<long> visitedIfds,
            ref DateTime? bestDate,
            ref int bestPriority)
        {
            long ifdPos = tiffStart + relativeIfdOffset;
            if (relativeIfdOffset == 0 || ifdPos < tiffStart || ifdPos + 2 > stream.Length || !visitedIfds.Add(ifdPos))
            {
                return;
            }

            ushort entryCount;
            if (!TryReadUInt16(stream, ifdPos, isLittleEndian, out entryCount))
            {
                return;
            }

            int cappedCount = Math.Min((int)entryCount, 512);
            long entriesStart = ifdPos + 2;
            for (int i = 0; i < cappedCount; i++)
            {
                long entryPos = entriesStart + (i * 12L);
                if (entryPos + 12 > stream.Length)
                {
                    break;
                }

                byte[] entry = ReadBytes(stream, entryPos, 12);
                if (entry == null)
                {
                    break;
                }

                ushort tag = ReadUInt16FromBuffer(entry, 0, isLittleEndian);
                ushort fieldType = ReadUInt16FromBuffer(entry, 2, isLittleEndian);
                uint count = ReadUInt32FromBuffer(entry, 4, isLittleEndian);
                uint valueOrOffset = ReadUInt32FromBuffer(entry, 8, isLittleEndian);

                if (tag == 0x8769 && (fieldType == 4 || fieldType == 3) && count >= 1)
                {
                    ReadIfdDateTags(stream, tiffStart, valueOrOffset, isLittleEndian, visitedIfds, ref bestDate, ref bestPriority);
                    continue;
                }

                int priority;
                if (tag == 0x9003)
                {
                    priority = 1; // DateTimeOriginal
                }
                else if (tag == 0x9004)
                {
                    priority = 2; // CreateDate / DateTimeDigitized
                }
                else if (tag == 0x0132)
                {
                    priority = 3; // ModifyDate / DateTime
                }
                else
                {
                    continue;
                }

                if (priority >= bestPriority || fieldType != 2 || count < 10)
                {
                    continue;
                }

                int byteCount = (int)Math.Min(count, 64u);
                byte[] textBytes;
                if (count <= 4)
                {
                    textBytes = new byte[byteCount];
                    Array.Copy(entry, 8, textBytes, 0, byteCount);
                }
                else
                {
                    textBytes = ReadBytes(stream, tiffStart + valueOrOffset, byteCount);
                }

                if (textBytes == null)
                {
                    continue;
                }

                string rawValue = Encoding.ASCII.GetString(textBytes).TrimEnd('\0');
                DateTime parsed;
                if (TryParseDateString(rawValue, out parsed))
                {
                    bestDate = parsed;
                    bestPriority = priority;
                }
            }
        }

        private static bool TryReadIsoBmffDate(Stream stream, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            DateTime? exifDate = null;
            DateTime? quickTimeTagDate = null;
            DateTime? mvhdDate = null;
            DateTime? tkhdDate = null;

            ScanIsoBoxes(
                stream,
                0,
                stream.Length,
                ref exifDate,
                ref quickTimeTagDate,
                ref mvhdDate,
                ref tkhdDate,
                0);

            DateTime? chosen = exifDate ?? quickTimeTagDate ?? mvhdDate ?? tkhdDate;
            if (chosen.HasValue)
            {
                captureDate = chosen.Value;
                return true;
            }

            return false;
        }

        private static void ScanIsoBoxes(
            Stream stream,
            long start,
            long end,
            ref DateTime? exifDate,
            ref DateTime? quickTimeTagDate,
            ref DateTime? mvhdDate,
            ref DateTime? tkhdDate,
            int depth)
        {
            if (depth > 8 || start < 0 || end > stream.Length)
            {
                return;
            }

            long pos = start;
            while (pos + 8 <= end)
            {
                uint size32;
                if (!TryReadUInt32(stream, pos, false, out size32))
                {
                    break;
                }

                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (typeBytes == null)
                {
                    break;
                }

                string boxType = Encoding.ASCII.GetString(typeBytes);
                long headerSize = 8;
                long boxSize;
                if (size32 == 1)
                {
                    ulong size64;
                    if (!TryReadUInt64(stream, pos + 8, false, out size64) || size64 < 16 || size64 > long.MaxValue)
                    {
                        break;
                    }

                    headerSize = 16;
                    boxSize = (long)size64;
                }
                else if (size32 == 0)
                {
                    boxSize = end - pos;
                }
                else
                {
                    boxSize = size32;
                }

                if (boxSize < headerSize || pos + boxSize > end)
                {
                    break;
                }

                long payloadStart = pos + headerSize;
                long boxEnd = pos + boxSize;

                if (boxType == "moov" || boxType == "trak" || boxType == "udta")
                {
                    ScanIsoBoxes(stream, payloadStart, boxEnd, ref exifDate, ref quickTimeTagDate, ref mvhdDate, ref tkhdDate, depth + 1);
                }
                else if (boxType == "meta")
                {
                    long metaStart = ResolveMetaChildBoxesStart(stream, payloadStart, boxEnd);
                    if (metaStart < boxEnd)
                    {
                        TryReadHeifExifFromMeta(stream, metaStart, boxEnd, ref exifDate);
                        ScanIsoBoxes(stream, metaStart, boxEnd, ref exifDate, ref quickTimeTagDate, ref mvhdDate, ref tkhdDate, depth + 1);
                    }
                }
                else if (boxType == "ilst")
                {
                    TryReadQuickTimeIlstDate(stream, payloadStart, boxEnd, ref quickTimeTagDate);
                }
                else if (boxType == "mvhd" && !mvhdDate.HasValue)
                {
                    DateTime parsed;
                    if (TryReadMovieOrTrackHeaderDate(stream, payloadStart, boxEnd, false, out parsed))
                    {
                        mvhdDate = parsed;
                    }
                }
                else if (boxType == "tkhd" && !tkhdDate.HasValue)
                {
                    DateTime parsed;
                    if (TryReadMovieOrTrackHeaderDate(stream, payloadStart, boxEnd, true, out parsed))
                    {
                        tkhdDate = parsed;
                    }
                }
                else if (boxType == "uuid" && !exifDate.HasValue && payloadStart + 16 <= boxEnd)
                {
                    byte[] uuid = ReadBytes(stream, payloadStart, 16);
                    if (uuid != null && uuid.SequenceEqual(CanonCr3Uuid))
                    {
                        ScanCanonCr3Boxes(stream, payloadStart + 16, boxEnd, ref exifDate);
                    }
                }

                pos = boxEnd;
            }
        }

        private static long ResolveMetaChildBoxesStart(Stream stream, long payloadStart, long boxEnd)
        {
            if (payloadStart + 8 <= boxEnd)
            {
                byte[] directType = ReadBytes(stream, payloadStart + 4, 4);
                if (directType != null)
                {
                    string fourCc = Encoding.ASCII.GetString(directType);
                    if (fourCc == "hdlr" || fourCc == "keys" || fourCc == "ilst" || fourCc == "iinf")
                    {
                        return payloadStart;
                    }
                }
            }

            return payloadStart + 4;
        }

        private static void ScanCanonCr3Boxes(Stream stream, long start, long end, ref DateTime? exifDate)
        {
            long pos = start;
            while (pos + 8 <= end)
            {
                uint size32;
                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (!TryReadUInt32(stream, pos, false, out size32) || typeBytes == null || size32 < 8 || pos + size32 > end)
                {
                    break;
                }

                string boxType = Encoding.ASCII.GetString(typeBytes);
                if (boxType == "CMT2" || boxType == "CMT1")
                {
                    DateTime parsed;
                    if (TryReadTiffDate(stream, pos + 8, out parsed))
                    {
                        exifDate = parsed;
                        if (boxType == "CMT2")
                        {
                            return;
                        }
                    }
                }

                pos += size32;
            }
        }

        private static bool TryReadMovieOrTrackHeaderDate(
            Stream stream,
            long payloadStart,
            long boxEnd,
            bool isTrackHeader,
            out DateTime date)
        {
            date = default(DateTime);
            if (payloadStart + 8 > boxEnd)
            {
                return false;
            }

            stream.Position = payloadStart;
            int version = stream.ReadByte();
            ulong secondsSince1904;
            if (version == 0)
            {
                uint sec32;
                if (!TryReadUInt32(stream, payloadStart + 4, false, out sec32))
                {
                    return false;
                }

                secondsSince1904 = sec32;
            }
            else if (version == 1 && payloadStart + 12 <= boxEnd)
            {
                if (!TryReadUInt64(stream, payloadStart + 4, false, out secondsSince1904))
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            if (secondsSince1904 == 0 || secondsSince1904 > (ulong)TimeSpan.MaxValue.TotalSeconds)
            {
                return false;
            }

            try
            {
                DateTime utc = QuickTimeEpochUtc.AddSeconds(secondsSince1904);
                DateTime local = utc.ToLocalTime();
                if (local.Year < 1970 || local.Year > 2100)
                {
                    return false;
                }

                // Track header fallback shares the exact same epoch format.
                _ = isTrackHeader;
                date = local;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TryReadQuickTimeIlstDate(Stream stream, long start, long end, ref DateTime? quickTimeTagDate)
        {
            if (quickTimeTagDate.HasValue)
            {
                return;
            }

            long pos = start;
            while (pos + 8 <= end)
            {
                uint size;
                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (!TryReadUInt32(stream, pos, false, out size) || typeBytes == null || size < 8 || pos + size > end)
                {
                    break;
                }

                if (typeBytes[0] == 0xA9 && typeBytes[1] == 'd' && typeBytes[2] == 'a' && typeBytes[3] == 'y')
                {
                    long itemEnd = pos + size;
                    long childPos = pos + 8;
                    while (childPos + 16 <= itemEnd)
                    {
                        uint dataSize;
                        byte[] dataType = ReadBytes(stream, childPos + 4, 4);
                        if (!TryReadUInt32(stream, childPos, false, out dataSize) || dataType == null || dataSize < 16 || childPos + dataSize > itemEnd)
                        {
                            break;
                        }

                        if (Encoding.ASCII.GetString(dataType) == "data")
                        {
                            int textLen = (int)Math.Min(dataSize - 16, 64u);
                            byte[] raw = ReadBytes(stream, childPos + 16, textLen);
                            DateTime parsed;
                            if (raw != null && TryParseDateString(Encoding.UTF8.GetString(raw), out parsed))
                            {
                                quickTimeTagDate = parsed;
                                return;
                            }
                        }

                        childPos += dataSize;
                    }
                }

                pos += size;
            }
        }

        private static void TryReadHeifExifFromMeta(Stream stream, long start, long end, ref DateTime? exifDate)
        {
            if (exifDate.HasValue)
            {
                return;
            }

            long iinfStart = -1;
            long iinfEnd = -1;
            long ilocStart = -1;
            long ilocEnd = -1;

            long pos = start;
            while (pos + 8 <= end)
            {
                uint size;
                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (!TryReadUInt32(stream, pos, false, out size) || typeBytes == null || size < 8 || pos + size > end)
                {
                    break;
                }

                string boxType = Encoding.ASCII.GetString(typeBytes);
                if (boxType == "iinf")
                {
                    iinfStart = pos + 8;
                    iinfEnd = pos + size;
                }
                else if (boxType == "iloc")
                {
                    ilocStart = pos + 8;
                    ilocEnd = pos + size;
                }

                pos += size;
            }

            if (iinfStart < 0 || ilocStart < 0)
            {
                return;
            }

            uint? exifItemId = FindHeifExifItemId(stream, iinfStart, iinfEnd);
            if (!exifItemId.HasValue)
            {
                return;
            }

            long itemOffset;
            long itemLength;
            if (!TryFindHeifItemLocation(stream, ilocStart, ilocEnd, exifItemId.Value, out itemOffset, out itemLength))
            {
                return;
            }

            if (itemOffset < 0 || itemOffset + 12 > stream.Length || itemLength < 12)
            {
                return;
            }

            uint tiffOffsetPrefix;
            if (!TryReadUInt32(stream, itemOffset, false, out tiffOffsetPrefix))
            {
                return;
            }

            long candidateStart = itemOffset + 4 + tiffOffsetPrefix;
            DateTime parsed;
            if (TryReadTiffDate(stream, candidateStart, out parsed))
            {
                exifDate = parsed;
                return;
            }

            // Some writers include an extra "Exif\0\0" header at candidateStart.
            if (TryReadTiffDate(stream, candidateStart + 6, out parsed))
            {
                exifDate = parsed;
            }
        }

        private static uint? FindHeifExifItemId(Stream stream, long start, long end)
        {
            if (start + 6 > end)
            {
                return null;
            }

            stream.Position = start;
            int version = stream.ReadByte();
            long pos;
            uint entryCount;
            if (version == 0)
            {
                ushort count16;
                if (!TryReadUInt16(stream, start + 4, false, out count16))
                {
                    return null;
                }

                entryCount = count16;
                pos = start + 6;
            }
            else if (start + 8 <= end)
            {
                if (!TryReadUInt32(stream, start + 4, false, out entryCount))
                {
                    return null;
                }

                pos = start + 8;
            }
            else
            {
                return null;
            }

            for (uint i = 0; i < Math.Min(entryCount, 1024u) && pos + 8 <= end; i++)
            {
                uint size;
                byte[] typeBytes = ReadBytes(stream, pos + 4, 4);
                if (!TryReadUInt32(stream, pos, false, out size) || typeBytes == null || size < 12 || pos + size > end)
                {
                    break;
                }

                if (Encoding.ASCII.GetString(typeBytes) == "infe")
                {
                    long infeData = pos + 8;
                    stream.Position = infeData;
                    int infeVersion = stream.ReadByte();
                    if (infeVersion == 2 && infeData + 12 <= pos + size)
                    {
                        ushort itemId;
                        byte[] itemType = ReadBytes(stream, infeData + 8, 4);
                        if (TryReadUInt16(stream, infeData + 4, false, out itemId)
                            && itemType != null
                            && Encoding.ASCII.GetString(itemType) == "Exif")
                        {
                            return itemId;
                        }
                    }
                    else if (infeVersion >= 3 && infeData + 14 <= pos + size)
                    {
                        uint itemId;
                        byte[] itemType = ReadBytes(stream, infeData + 10, 4);
                        if (TryReadUInt32(stream, infeData + 4, false, out itemId)
                            && itemType != null
                            && Encoding.ASCII.GetString(itemType) == "Exif")
                        {
                            return itemId;
                        }
                    }
                }

                pos += size;
            }

            return null;
        }

        private static bool TryFindHeifItemLocation(
            Stream stream,
            long start,
            long end,
            uint targetItemId,
            out long offset,
            out long length)
        {
            offset = 0;
            length = 0;
            if (start + 8 > end)
            {
                return false;
            }

            stream.Position = start;
            int version = stream.ReadByte();
            stream.Position = start + 4;
            int sizes1 = stream.ReadByte();
            int sizes2 = stream.ReadByte();
            int offsetSize = (sizes1 >> 4) & 0x0F;
            int lengthSize = sizes1 & 0x0F;
            int baseOffsetSize = (sizes2 >> 4) & 0x0F;
            int indexSize = (version == 1 || version == 2) ? (sizes2 & 0x0F) : 0;

            uint itemCount;
            long pos;
            if (version < 2)
            {
                ushort count16;
                if (!TryReadUInt16(stream, start + 6, false, out count16))
                {
                    return false;
                }

                itemCount = count16;
                pos = start + 8;
            }
            else if (start + 10 <= end)
            {
                if (!TryReadUInt32(stream, start + 6, false, out itemCount))
                {
                    return false;
                }

                pos = start + 10;
            }
            else
            {
                return false;
            }

            for (uint i = 0; i < Math.Min(itemCount, 1024u) && pos < end; i++)
            {
                ulong itemId;
                if (!TryReadSizedUInt(stream, ref pos, end, version == 2 ? 4 : 2, out itemId))
                {
                    return false;
                }

                int constructionMethod = 0;
                if (version == 1 || version == 2)
                {
                    ulong cm;
                    if (!TryReadSizedUInt(stream, ref pos, end, 2, out cm))
                    {
                        return false;
                    }

                    constructionMethod = (int)(cm & 0x0F);
                }

                ulong dataRefIndex;
                ulong baseOffset;
                ulong extentCount;
                if (!TryReadSizedUInt(stream, ref pos, end, 2, out dataRefIndex)
                    || !TryReadSizedUInt(stream, ref pos, end, baseOffsetSize, out baseOffset)
                    || !TryReadSizedUInt(stream, ref pos, end, 2, out extentCount))
                {
                    return false;
                }

                for (ulong e = 0; e < Math.Min(extentCount, 64ul); e++)
                {
                    ulong extentIndex;
                    ulong extentOffset;
                    ulong extentLength;
                    if (!TryReadSizedUInt(stream, ref pos, end, indexSize, out extentIndex)
                        || !TryReadSizedUInt(stream, ref pos, end, offsetSize, out extentOffset)
                        || !TryReadSizedUInt(stream, ref pos, end, lengthSize, out extentLength))
                    {
                        return false;
                    }

                    if (e == 0 && itemId == targetItemId && constructionMethod == 0 && dataRefIndex == 0)
                    {
                        offset = (long)(baseOffset + extentOffset);
                        length = (long)extentLength;
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool TryReadWicDate(string path, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(
                        stream,
                        BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    if (decoder.Frames.Count == 0)
                    {
                        return false;
                    }

                    var metadata = decoder.Frames[0].Metadata as BitmapMetadata;
                    if (metadata == null)
                    {
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(metadata.DateTaken)
                        && DateTime.TryParse(metadata.DateTaken, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out captureDate))
                    {
                        return captureDate.Year >= 1900;
                    }

                    string[] metadataQueries =
                    {
                        "/app1/ifd/exif:{ushort=36867}",
                        "/app1/ifd/exif:{ushort=36868}",
                        "/app1/ifd:{ushort=306}"
                    };

                    foreach (string query in metadataQueries)
                    {
                        object value = metadata.GetQuery(query);
                        string text = value as string;
                        if (text != null && TryParseDateString(text, out captureDate))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Format not supported by installed WIC codecs; fall through to Shell / file mtime.
            }

            return false;
        }

        private static bool TryReadShellPropertyDate(string path, out DateTime captureDate)
        {
            captureDate = default(DateTime);
            IPropertyStore propertyStore = null;
            try
            {
                Guid iidPropertyStore = typeof(IPropertyStore).GUID;
                int hr = SHGetPropertyStoreFromParsingName(
                    path,
                    IntPtr.Zero,
                    GetPropertyStoreFlags.Default,
                    ref iidPropertyStore,
                    out propertyStore);
                if (hr != 0 || propertyStore == null)
                {
                    return false;
                }

                string[] propertyNames =
                {
                    "System.Photo.DateTaken",
                    "System.Media.DateEncoded"
                };

                foreach (string propertyName in propertyNames)
                {
                    PropertyKey key;
                    if (PSGetPropertyKeyFromName(propertyName, out key) != 0)
                    {
                        continue;
                    }

                    PropVariant pv;
                    if (propertyStore.GetValue(ref key, out pv) != 0)
                    {
                        continue;
                    }

                    try
                    {
                        if (TryConvertPropVariantToDate(pv, out captureDate))
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            catch
            {
                // Shell property store unavailable for this file.
            }
            finally
            {
                if (propertyStore != null)
                {
                    Marshal.ReleaseComObject(propertyStore);
                }
            }

            return false;
        }

        private static bool TryConvertPropVariantToDate(PropVariant pv, out DateTime date)
        {
            date = default(DateTime);
            const ushort VtFileTime = 64;
            const ushort VtBstr = 8;
            const ushort VtLpwstr = 31;

            if (pv.vt == VtFileTime)
            {
                long fileTime = IntPtr.Size == 8
                    ? pv.ptr1.ToInt64()
                    : (((long)(uint)pv.ptr2.ToInt32() << 32) | (uint)pv.ptr1.ToInt32());
                if (fileTime <= 0)
                {
                    return false;
                }

                DateTime local = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                if (local.Year < 1970 || local.Year > 2100)
                {
                    return false;
                }

                date = local;
                return true;
            }

            if ((pv.vt == VtLpwstr || pv.vt == VtBstr) && pv.ptr1 != IntPtr.Zero)
            {
                string raw = Marshal.PtrToStringUni(pv.ptr1);
                return TryParseDateString(raw, out date);
            }

            return false;
        }

        private static bool TryParseXmpDate(string text, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            Match match = XmpDatePattern.Match(text);
            return match.Success && TryParseDateString(match.Groups[1].Value, out date);
        }

        private static bool TryParseDateString(string value, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            Match match = ExifDatePattern.Match(value);
            if (!match.Success)
            {
                return false;
            }

            int year;
            int month;
            int day;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out year)
                || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out month)
                || !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out day))
            {
                return false;
            }

            if (year < 1900 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            date = new DateTime(year, month, day);
            return true;
        }

        private static byte[] ReadBytes(Stream stream, long offset, int count)
        {
            if (offset < 0 || count < 0 || offset + count > stream.Length)
            {
                return null;
            }

            byte[] buffer = new byte[count];
            stream.Position = offset;
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, totalRead, count - totalRead);
                if (read <= 0)
                {
                    return null;
                }

                totalRead += read;
            }

            return buffer;
        }

        private static bool TryReadUInt16(Stream stream, long offset, bool isLittleEndian, out ushort value)
        {
            value = 0;
            byte[] buffer = ReadBytes(stream, offset, 2);
            if (buffer == null)
            {
                return false;
            }

            value = ReadUInt16FromBuffer(buffer, 0, isLittleEndian);
            return true;
        }

        private static bool TryReadUInt32(Stream stream, long offset, bool isLittleEndian, out uint value)
        {
            value = 0;
            byte[] buffer = ReadBytes(stream, offset, 4);
            if (buffer == null)
            {
                return false;
            }

            value = ReadUInt32FromBuffer(buffer, 0, isLittleEndian);
            return true;
        }

        private static bool TryReadUInt64(Stream stream, long offset, bool isLittleEndian, out ulong value)
        {
            value = 0;
            byte[] buffer = ReadBytes(stream, offset, 8);
            if (buffer == null)
            {
                return false;
            }

            value = 0;
            if (isLittleEndian)
            {
                for (int i = 7; i >= 0; i--)
                {
                    value = (value << 8) | buffer[i];
                }
            }
            else
            {
                for (int i = 0; i < 8; i++)
                {
                    value = (value << 8) | buffer[i];
                }
            }

            return true;
        }

        private static bool TryReadSizedUInt(Stream stream, ref long pos, long end, int byteSize, out ulong value)
        {
            value = 0;
            if (byteSize == 0)
            {
                return true;
            }

            if (byteSize < 0 || byteSize > 8 || pos + byteSize > end)
            {
                return false;
            }

            byte[] buffer = ReadBytes(stream, pos, byteSize);
            if (buffer == null)
            {
                return false;
            }

            for (int i = 0; i < byteSize; i++)
            {
                value = (value << 8) | buffer[i];
            }

            pos += byteSize;
            return true;
        }

        private static ushort ReadUInt16FromBuffer(byte[] buffer, int offset, bool isLittleEndian)
        {
            return isLittleEndian
                ? (ushort)(buffer[offset] | (buffer[offset + 1] << 8))
                : (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
        }

        private static uint ReadUInt32FromBuffer(byte[] buffer, int offset, bool isLittleEndian)
        {
            return isLittleEndian
                ? (uint)(buffer[offset]
                    | (buffer[offset + 1] << 8)
                    | (buffer[offset + 2] << 16)
                    | (buffer[offset + 3] << 24))
                : (uint)((buffer[offset] << 24)
                    | (buffer[offset + 1] << 16)
                    | (buffer[offset + 2] << 8)
                    | buffer[offset + 3]);
        }

        private enum GetPropertyStoreFlags
        {
            Default = 0
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort vt;
            public ushort wReserved1;
            public ushort wReserved2;
            public ushort wReserved3;
            public IntPtr ptr1;
            public IntPtr ptr2;
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            int GetCount(out uint cProps);
            int GetAt(uint iProp, out PropertyKey pkey);

            [PreserveSig]
            int GetValue(ref PropertyKey key, out PropVariant pv);

            int SetValue(ref PropertyKey key, ref PropVariant pv);
            int Commit();
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHGetPropertyStoreFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            GetPropertyStoreFlags flags,
            ref Guid riid,
            out IPropertyStore ppv);

        [DllImport("propsys.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int PSGetPropertyKeyFromName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszName,
            out PropertyKey ppropkey);

        [DllImport("ole32.dll", PreserveSig = true)]
        private static extern int PropVariantClear(ref PropVariant pvar);
    }
}
