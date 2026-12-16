using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImageDups
{
    internal sealed class ImageConversionProgress
    {
        public int Completed { get; private set; }
        public int Total { get; private set; }
        public string CurrentFileName { get; private set; }

        public ImageConversionProgress(int completed, int total, string currentFileName)
        {
            Completed = completed;
            Total = total;
            CurrentFileName = currentFileName;
        }
    }

    internal sealed class ImageConversionResult
    {
        public int TotalFiles { get; private set; }
        public int Converted { get; private set; }
        public int Skipped { get; private set; }
        public int Failed { get; private set; }
        public List<string> Failures { get; private set; }

        public ImageConversionResult(
            int totalFiles,
            int converted,
            int skipped,
            int failed,
            IEnumerable<string> failures)
        {
            TotalFiles = totalFiles;
            Converted = converted;
            Skipped = skipped;
            Failed = failed;
            Failures = failures.ToList();
        }
    }

    internal static class ImageToJpgConverter
    {
        private const int JpegQualityLevel = 95;

        public static ImageConversionResult ConvertAll(
            string sourceFolder,
            string sourceExtension,
            bool applyExifOrientation,
            string missingCodecHint,
            IProgress<ImageConversionProgress> progress,
            Action<string> logInfo,
            Action<string, Exception> logError)
        {
            string sourceRoot = Path.GetFullPath(sourceFolder);
            List<string> files = Directory
                .EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetExtension(path), sourceExtension, StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int total = files.Count;
            if (total == 0)
            {
                return new ImageConversionResult(0, 0, 0, 0, Enumerable.Empty<string>());
            }

            string formatLabel = sourceExtension.TrimStart('.').ToUpperInvariant();
            int converted = 0;
            int skipped = 0;
            int failed = 0;
            var failures = new List<string>();

            for (int i = 0; i < total; i++)
            {
                string sourceFile = files[i];
                progress?.Report(new ImageConversionProgress(i, total, Path.GetFileName(sourceFile)));

                string jpgFile = Path.ChangeExtension(sourceFile, ".jpg");
                if (File.Exists(jpgFile))
                {
                    logInfo?.Invoke("Skipped (JPG already exists): " + jpgFile);
                    skipped++;
                    continue;
                }

                try
                {
                    ConvertSingleFile(sourceFile, jpgFile, applyExifOrientation);
                    logInfo?.Invoke(string.Format(CultureInfo.InvariantCulture, "Converted {0} to JPG: {1}", formatLabel, sourceFile));
                    converted++;
                }
                catch (Exception ex)
                {
                    TryDeletePartialFile(jpgFile);
                    failed++;
                    string reason = IsMissingCodecException(ex) && !string.IsNullOrWhiteSpace(missingCodecHint)
                        ? ex.Message + " (" + missingCodecHint + ")"
                        : ex.Message;
                    failures.Add(sourceFile + ": " + reason);
                    logError?.Invoke("Failed to convert " + sourceFile + ".", ex);
                }
            }

            progress?.Report(new ImageConversionProgress(total, total, string.Empty));
            return new ImageConversionResult(total, converted, skipped, failed, failures);
        }

        private static void ConvertSingleFile(string sourceFile, string jpgFile, bool applyExifOrientation)
        {
            BitmapSource rgbFrame;
            using (var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                BitmapDecoder decoder = BitmapDecoder.Create(
                    input,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                {
                    throw new InvalidDataException("The image file contains no image frames.");
                }

                BitmapFrame frame = decoder.Frames[0];
                BitmapSource oriented = applyExifOrientation ? ApplyExifOrientation(frame) : (BitmapSource)frame;

                if (oriented.Format == PixelFormats.Bgr24)
                {
                    rgbFrame = oriented;
                }
                else
                {
                    var converted = new FormatConvertedBitmap();
                    converted.BeginInit();
                    converted.Source = oriented;
                    converted.DestinationFormat = PixelFormats.Bgr24;
                    converted.EndInit();
                    converted.Freeze();
                    rgbFrame = converted;
                }
            }

            var encoder = new JpegBitmapEncoder
            {
                QualityLevel = JpegQualityLevel
            };
            encoder.Frames.Add(BitmapFrame.Create(rgbFrame));

            using (var output = new FileStream(jpgFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(output);
            }
        }

        private static BitmapSource ApplyExifOrientation(BitmapFrame frame)
        {
            int orientation = ReadExifOrientation(frame.Metadata as BitmapMetadata);
            Transform transform = null;
            switch (orientation)
            {
                case 2:
                    transform = new ScaleTransform(-1, 1);
                    break;
                case 3:
                    transform = new RotateTransform(180);
                    break;
                case 4:
                    transform = new ScaleTransform(1, -1);
                    break;
                case 5:
                    transform = CreateTransformGroup(new RotateTransform(90), new ScaleTransform(-1, 1));
                    break;
                case 6:
                    transform = new RotateTransform(90);
                    break;
                case 7:
                    transform = CreateTransformGroup(new RotateTransform(270), new ScaleTransform(-1, 1));
                    break;
                case 8:
                    transform = new RotateTransform(270);
                    break;
            }

            if (transform == null)
            {
                return frame;
            }

            var transformed = new TransformedBitmap();
            transformed.BeginInit();
            transformed.Source = frame;
            transformed.Transform = transform;
            transformed.EndInit();
            transformed.Freeze();
            return transformed;
        }

        private static TransformGroup CreateTransformGroup(params Transform[] transforms)
        {
            var group = new TransformGroup();
            foreach (Transform transform in transforms)
            {
                group.Children.Add(transform);
            }

            return group;
        }

        private static int ReadExifOrientation(BitmapMetadata metadata)
        {
            if (metadata == null)
            {
                return 1;
            }

            string[] queries =
            {
                "System.Photo.Orientation",
                "/ifd/{ushort=274}",
                "/app1/ifd/{ushort=274}"
            };

            foreach (string query in queries)
            {
                try
                {
                    object value = metadata.GetQuery(query);
                    if (value != null)
                    {
                        int orientation = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                        if (orientation >= 1 && orientation <= 8)
                        {
                            return orientation;
                        }
                    }
                }
                catch
                {
                    // Query path not present for this codec/file; try next query.
                }
            }

            return 1;
        }

        private static bool IsMissingCodecException(Exception ex)
        {
            return ex is NotSupportedException
                || ex is FileFormatException
                || ex is COMException;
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
    }
}
