using Microsoft.VisualBasic.FileIO;
using log4net;
using log4net.Appender;
using log4net.Layout;
using log4net.Repository.Hierarchy;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using WinForms = System.Windows.Forms;

namespace ImageDups
{
    public partial class MainWindow : Window
    {
        private static readonly HashSet<string> ImageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".bmp", ".gif", ".jpeg", ".jpg", ".png", ".tif", ".tiff"
        };
        private static readonly HashSet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".3gp", ".avi", ".flv", ".m2ts", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg",
            ".mpg", ".mts", ".ogv", ".ts", ".vob", ".webm", ".wmv"
        };
        private const int PerceptualHashSize = 32;
        private const int LowFrequencySize = 8;
        private const int PerceptualHashBitCount = LowFrequencySize * LowFrequencySize;
        private const int MinimumPerceptualSimilarity = 90;
        private const int MaximumPerceptualSimilarity = 100;
        private const int EtaAverageUpdateInterval = 5;
        private const string ComparingImagesStage = "Comparing image similarity and exact video content";
        private const string IndexCacheFileName = ".imagedups-index-v2.cache";
        private static readonly ILog Logger = LogManager.GetLogger(typeof(MainWindow));
        private static readonly double[,] DctCosines = CreateDctCosines();

        public ObservableCollection<ImageMatch> Matches { get; private set; }
        private bool isComparing;
        private bool isFolderMaintenanceRunning;
        private bool isIndexing;
        private bool isIndexingPaused;
        private int nextEtaAverageUpdate = EtaAverageUpdateInterval;
        private double? etaAverageSecondsPerImage;
        private string etaEstimateStage;
        private readonly ManualResetEventSlim indexingPause = new ManualResetEventSlim(true);
        private int byteSimilarityThreshold = 96;
        private int perceptualSimilarityThreshold = 100;

        public MainWindow()
        {
            InitializeComponent();
            ConfigureLogging();
            Matches = new ObservableCollection<ImageMatch>();
            DataContext = this;
            ByteThresholdTextBlock.Text = byteSimilarityThreshold + "%";
            PHashThresholdTextBlock.Text = perceptualSimilarityThreshold + "%";
            string savedMasterFolder = Properties.Settings.Default.MasterFolderPath;
            if (Directory.Exists(savedMasterFolder))
            {
                MasterFolderTextBox.Text = savedMasterFolder;
            }

            string savedCurrentFolder = Properties.Settings.Default.CurrentFolderPath;
            if (Directory.Exists(savedCurrentFolder))
            {
                CurrentFolderTextBox.Text = savedCurrentFolder;
            }

            UpdateCacheStatus();
            UpdateThresholdControlState();
            string applicationVersion = Assembly.GetExecutingAssembly()
                .GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false)
                .Cast<AssemblyInformationalVersionAttribute>()
                .Single()
                .InformationalVersion;
            Logger.Info("Application started. Version: " + applicationVersion + ".");
        }

        private void ChooseMasterFolder_Click(object sender, RoutedEventArgs e)
        {
            string folder = ChooseFolder(
                "Select the folder containing your master images and videos.",
                MasterFolderTextBox.Text);
            if (folder != null)
            {
                MasterFolderTextBox.Text = folder;
                Properties.Settings.Default.MasterFolderPath = folder;
                Properties.Settings.Default.Save();
                ResetImageCounts();
                UpdateCacheStatus();
                Logger.Info("Master folder selected: " + folder);
                ClearResults();
            }
        }

        private static bool FileMatchesIndexedState(
            string path,
            long expectedLength,
            long expectedLastWriteTimeUtcTicks)
        {
            var file = new FileInfo(path);
            return file.Exists
                && file.Length == expectedLength
                && file.LastWriteTimeUtc.Ticks == expectedLastWriteTimeUtcTicks;
        }

        private void ChooseCurrentFolder_Click(object sender, RoutedEventArgs e)
        {
            string folder = ChooseFolder(
                "Select the folder containing the images and videos to compare.",
                CurrentFolderTextBox.Text);
            if (folder != null)
            {
                CurrentFolderTextBox.Text = folder;
                Properties.Settings.Default.CurrentFolderPath = folder;
                Properties.Settings.Default.Save();
                ResetImageCounts();
                UpdateCacheStatus();
                Logger.Info("Current media folder selected: " + folder);
                ClearResults();
            }
        }

        private void FolderMenuButton_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button?.ContextMenu == null)
            {
                return;
            }

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private void SetFolderSelectionEnabled(bool enabled)
        {
            ChooseMasterFolderButton.IsEnabled = enabled;
            MasterFolderMenuButton.IsEnabled = enabled;
            ChooseCurrentFolderButton.IsEnabled = enabled;
            CurrentFolderMenuButton.IsEnabled = enabled;
        }

        private async void SortMasterMediaByMonth_Click(object sender, RoutedEventArgs e)
        {
            await SortFolderMediaByMonthAsync(MasterFolderTextBox.Text, "master storage");
        }

        private async void SortCurrentMediaByMonth_Click(object sender, RoutedEventArgs e)
        {
            await SortFolderMediaByMonthAsync(CurrentFolderTextBox.Text, "current files");
        }

        private async void DeleteMasterEmptyFolders_Click(object sender, RoutedEventArgs e)
        {
            await DeleteEmptyFoldersAsync(MasterFolderTextBox.Text, "master storage");
        }

        private async void DeleteCurrentEmptyFolders_Click(object sender, RoutedEventArgs e)
        {
            await DeleteEmptyFoldersAsync(CurrentFolderTextBox.Text, "current files");
        }

        private async void DeleteMasterCacheFiles_Click(object sender, RoutedEventArgs e)
        {
            await DeleteCacheFilesAsync(MasterFolderTextBox.Text, "master storage");
        }

        private async void DeleteCurrentCacheFiles_Click(object sender, RoutedEventArgs e)
        {
            await DeleteCacheFilesAsync(CurrentFolderTextBox.Text, "current files");
        }

        private async void ConvertMasterHeicToJpg_Click(object sender, RoutedEventArgs e)
        {
            await ConvertHeicToJpgAsync(MasterFolderTextBox.Text, "master storage");
        }

        private async void ConvertCurrentHeicToJpg_Click(object sender, RoutedEventArgs e)
        {
            await ConvertHeicToJpgAsync(CurrentFolderTextBox.Text, "current files");
        }

        private async void ConvertMasterNefToJpg_Click(object sender, RoutedEventArgs e)
        {
            await ConvertNefToJpgAsync(MasterFolderTextBox.Text, "master storage");
        }

        private async void ConvertCurrentNefToJpg_Click(object sender, RoutedEventArgs e)
        {
            await ConvertNefToJpgAsync(CurrentFolderTextBox.Text, "current files");
        }

        private async void ExtractMasterMotionPhotos_Click(object sender, RoutedEventArgs e)
        {
            await ExtractMotionPhotosToMp4Async(MasterFolderTextBox.Text, "master storage");
        }

        private async void ExtractCurrentMotionPhotos_Click(object sender, RoutedEventArgs e)
        {
            await ExtractMotionPhotosToMp4Async(CurrentFolderTextBox.Text, "current files");
        }

        private void PreviewTile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount != 2)
            {
                return;
            }

            var preview = sender as FrameworkElement;
            string path = preview == null ? null : preview.Tag as string;
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            e.Handled = true;
            if (!File.Exists(path))
            {
                Logger.Warn("Cannot open a preview file that no longer exists: " + path);
                MessageBox.Show(
                    this,
                    "This file no longer exists:\n\n" + path,
                    "File not found",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Win32Exception ex)
            {
                Logger.Warn("Windows could not open the preview file: " + path, ex);
                MessageBox.Show(
                    this,
                    "Windows could not open this file with its associated application.\n\n" + ex.Message,
                    "Unable to open file",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch (InvalidOperationException ex)
            {
                Logger.Warn("Could not start the associated application for: " + path, ex);
                MessageBox.Show(
                    this,
                    "The associated application could not be started.\n\n" + ex.Message,
                    "Unable to open file",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void SetFolderMaintenanceActive(bool active)
        {
            isFolderMaintenanceRunning = active;
            CompareButton.IsEnabled = !active;
            DeleteButton.IsEnabled = !active && Matches.Count > 0;
            SetFolderSelectionEnabled(!active);
            CompareImagesCheckBox.IsEnabled = !active;
            CompareVideosCheckBox.IsEnabled = !active;
            UpdateThresholdControlState();
        }

        private bool ConfirmFolderMaintenanceAction(
            string folderPath,
            string folderLabel,
            string actionDescription,
            string confirmationPrompt,
            string confirmationTitle)
        {
            if (isComparing || isFolderMaintenanceRunning)
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                MessageBox.Show(
                    this,
                    "Choose an existing " + folderLabel + " folder before " + actionDescription + ".",
                    "Folder required",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return false;
            }

            MessageBoxResult confirmation = MessageBox.Show(
                this,
                confirmationPrompt,
                confirmationTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            return confirmation == MessageBoxResult.Yes;
        }

        private void ShowFolderMaintenanceResult(string title, string summary, IList<string> failures)
        {
            if (failures.Count > 0)
            {
                var details = new List<string>
                {
                    summary,
                    string.Empty,
                    "Failures:"
                };
                details.AddRange(failures.Take(10));
                if (failures.Count > 10)
                {
                    details.Add("...and " + (failures.Count - 10) + " more. See the log for full details.");
                }

                MessageBox.Show(
                    this,
                    string.Join("\n", details),
                    title + " completed with errors",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(
                    this,
                    summary,
                    title + " complete",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        private async Task SortFolderMediaByMonthAsync(string folderPath, string folderLabel)
        {
            string prompt = "Organize all supported image and video files in:\n\n"
                + folderPath
                + "\n\ninto \"MMM YYYY\" subfolders by capture date (or last-modified date if unavailable)?";
            if (!ConfirmFolderMaintenanceAction(
                folderPath,
                folderLabel,
                "sorting media by month",
                prompt,
                "Sort media by month"))
            {
                return;
            }

            SetFolderMaintenanceActive(true);
            ClearResults();
            ResetImageCounts();
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Scanning " + folderLabel + " media files to sort by month...";
            Logger.Info("Sort media by month started for " + folderLabel + ": " + folderPath);

            var progress = new Progress<SortMediaProgress>(state =>
            {
                ProgressBar.Value = state.Total == 0 ? 100 : state.Completed * 100.0 / state.Total;
                StatusTextBlock.Text = string.IsNullOrEmpty(state.CurrentFileName)
                    ? "Finishing sort..."
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "Sorting {0} ({1} of {2}): {3}",
                        folderLabel,
                        state.Completed + 1,
                        state.Total,
                        state.CurrentFileName);
            });

            try
            {
                SortMediaResult result = await Task.Run(() => MediaMonthSorter.OrganizeByMonth(
                    folderPath,
                    progress,
                    message => Logger.Info(message),
                    (message, ex) => Logger.Error(message, ex)));

                ProgressBar.Value = 100;
                if (result.TotalFiles == 0)
                {
                    StatusTextBlock.Text = "No supported image or video files found in " + folderLabel + ".";
                    Logger.Info("Sort media by month finished: no supported image or video files found.");
                    MessageBox.Show(
                        this,
                        "No supported image or video files were found in:\n\n" + folderPath,
                        "Sort media by month",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                string summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "Sort finished: {0} moved, {1} already organized, {2} failed.",
                    result.Moved,
                    result.AlreadyOrganized,
                    result.Failed);
                StatusTextBlock.Text = summary;
                Logger.Info("Sort media by month completed for " + folderLabel + ". " + summary
                    + " Fallback to last-modified date: " + result.FallbackDateCount + ".");
                ShowFolderMaintenanceResult("Sort media by month", summary, result.Failures);
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = "Sort media by month failed.";
                Logger.Error("Sort media by month failed for " + folderPath + ".", ex);
                MessageBox.Show(
                    this,
                    "Could not sort media by month:\n\n" + ex.Message,
                    "Sort media by month error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                SetFolderMaintenanceActive(false);
            }
        }

        private Task ConvertHeicToJpgAsync(string folderPath, string folderLabel)
        {
            return ConvertImagesToJpgAsync(
                folderPath,
                folderLabel,
                ".heic",
                false,
                "Install Windows HEIF/HEVC Image Extensions if missing.");
        }

        private Task ConvertNefToJpgAsync(string folderPath, string folderLabel)
        {
            return ConvertImagesToJpgAsync(
                folderPath,
                folderLabel,
                ".nef",
                true,
                "Install Windows Raw Image Extension if missing.");
        }

        private async Task ConvertImagesToJpgAsync(
            string folderPath,
            string folderLabel,
            string sourceExtension,
            bool applyExifOrientation,
            string missingCodecHint)
        {
            string formatLabel = sourceExtension.TrimStart('.').ToUpperInvariant();
            string title = "Convert " + formatLabel + " to JPG";
            string prompt = "Convert all " + sourceExtension + " files in:\n\n"
                + folderPath
                + "\n\nand all its subfolders to .jpg (existing .jpg files will be skipped, and original "
                + sourceExtension + " files will be kept)?";
            if (!ConfirmFolderMaintenanceAction(
                folderPath,
                folderLabel,
                "converting " + formatLabel + " files to JPG",
                prompt,
                title))
            {
                return;
            }

            SetFolderMaintenanceActive(true);
            ClearResults();
            ResetImageCounts();
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Scanning " + folderLabel + " for " + formatLabel + " files...";
            Logger.Info(title + " started for " + folderLabel + ": " + folderPath);

            var progress = new Progress<ImageConversionProgress>(state =>
            {
                ProgressBar.Value = state.Total == 0 ? 100 : state.Completed * 100.0 / state.Total;
                StatusTextBlock.Text = string.IsNullOrEmpty(state.CurrentFileName)
                    ? "Finishing " + formatLabel + " to JPG conversion..."
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "Converting {0} ({1} of {2}): {3}",
                        formatLabel,
                        state.Completed + 1,
                        state.Total,
                        state.CurrentFileName);
            });

            try
            {
                ImageConversionResult result = await Task.Run(() => ImageToJpgConverter.ConvertAll(
                    folderPath,
                    sourceExtension,
                    applyExifOrientation,
                    missingCodecHint,
                    progress,
                    message => Logger.Info(message),
                    (message, ex) => Logger.Error(message, ex)));

                ProgressBar.Value = 100;
                if (result.TotalFiles == 0)
                {
                    StatusTextBlock.Text = "No " + formatLabel + " files found in " + folderLabel + ".";
                    Logger.Info(title + " finished: no " + formatLabel + " files found.");
                    MessageBox.Show(
                        this,
                        "No " + sourceExtension + " files were found in:\n\n" + folderPath,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                string summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} conversion finished: {1} converted, {2} skipped, {3} failed.",
                    formatLabel,
                    result.Converted,
                    result.Skipped,
                    result.Failed);
                StatusTextBlock.Text = summary;
                Logger.Info(title + " completed for " + folderLabel + ". " + summary);
                ShowFolderMaintenanceResult(title, summary, result.Failures);
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = formatLabel + " to JPG conversion failed.";
                Logger.Error(title + " failed for " + folderPath + ".", ex);
                MessageBox.Show(
                    this,
                    "Could not convert " + formatLabel + " files to JPG:\n\n" + ex.Message,
                    title + " error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                SetFolderMaintenanceActive(false);
            }
        }

        private async Task ExtractMotionPhotosToMp4Async(string folderPath, string folderLabel)
        {
            const string title = "Extract Motion Photos to MP4";
            string prompt = "Extract embedded MP4 videos from all Pixel Motion Photo files (.mp, .mp.jpg, .mp.jpeg) in:\n\n"
                + folderPath
                + "\n\nand all its subfolders (existing .mp4 files will be skipped, and original Motion Photo files will be kept)?";
            if (!ConfirmFolderMaintenanceAction(
                folderPath,
                folderLabel,
                "extracting Motion Photos to MP4",
                prompt,
                title))
            {
                return;
            }

            SetFolderMaintenanceActive(true);
            ClearResults();
            ResetImageCounts();
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Scanning " + folderLabel + " for Pixel Motion Photo files...";
            Logger.Info(title + " started for " + folderLabel + ": " + folderPath);

            var progress = new Progress<MotionPhotoExtractionProgress>(state =>
            {
                ProgressBar.Value = state.Total == 0 ? 100 : state.Completed * 100.0 / state.Total;
                StatusTextBlock.Text = string.IsNullOrEmpty(state.CurrentFileName)
                    ? "Finishing Motion Photo extraction..."
                    : string.Format(
                        CultureInfo.InvariantCulture,
                        "Extracting MP4 ({0} of {1}): {2}",
                        state.Completed + 1,
                        state.Total,
                        state.CurrentFileName);
            });

            try
            {
                MotionPhotoExtractionResult result = await Task.Run(() => MotionPhotoExtractor.ExtractAll(
                    folderPath,
                    progress,
                    message => Logger.Info(message),
                    (message, ex) => Logger.Error(message, ex)));

                ProgressBar.Value = 100;
                if (result.TotalFiles == 0)
                {
                    StatusTextBlock.Text = "No Pixel Motion Photo files found in " + folderLabel + ".";
                    Logger.Info(title + " finished: no Pixel Motion Photo files found.");
                    MessageBox.Show(
                        this,
                        "No Pixel Motion Photo files (.mp, .mp.jpg, .mp.jpeg) were found in:\n\n" + folderPath,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }

                string summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "Motion Photo extraction finished: {0} extracted, {1} skipped, {2} failed.",
                    result.Extracted,
                    result.Skipped,
                    result.Failed);
                StatusTextBlock.Text = summary;
                Logger.Info(title + " completed for " + folderLabel + ". " + summary);
                ShowFolderMaintenanceResult(title, summary, result.Failures);
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = "Motion Photo extraction failed.";
                Logger.Error(title + " failed for " + folderPath + ".", ex);
                MessageBox.Show(
                    this,
                    "Could not extract Motion Photos to MP4:\n\n" + ex.Message,
                    title + " error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                SetFolderMaintenanceActive(false);
            }
        }

        private Task DeleteEmptyFoldersAsync(string folderPath, string folderLabel)
        {
            string prompt = "Delete all empty subfolders inside:\n\n"
                + folderPath
                + "\n\nThe selected folder itself will not be deleted.";
            return RunFolderCleanupAsync(
                folderPath,
                folderLabel,
                "deleting empty folders",
                prompt,
                "Delete empty folders",
                "Deleting empty folders in " + folderLabel + "...",
                "Empty folder cleanup finished",
                DeleteEmptySubfolders);
        }

        private Task DeleteCacheFilesAsync(string folderPath, string folderLabel)
        {
            string prompt = "Delete all \"" + IndexCacheFileName + "\" cache files inside:\n\n"
                + folderPath
                + "\n\nand all its subfolders?\n\nThe next comparison will re-index those media files.";
            return RunFolderCleanupAsync(
                folderPath,
                folderLabel,
                "deleting cache files",
                prompt,
                "Delete cache files",
                "Deleting cache files in " + folderLabel + "...",
                "Cache file cleanup finished",
                DeleteCacheFilesInTree);
        }

        private async Task RunFolderCleanupAsync(
            string folderPath,
            string folderLabel,
            string actionDescription,
            string confirmationPrompt,
            string confirmationTitle,
            string progressText,
            string summaryPrefix,
            Func<string, FolderCleanupResult> cleanupAction)
        {
            if (!ConfirmFolderMaintenanceAction(
                folderPath,
                folderLabel,
                actionDescription,
                confirmationPrompt,
                confirmationTitle))
            {
                return;
            }

            SetFolderMaintenanceActive(true);
            ProgressBar.IsIndeterminate = true;
            StatusTextBlock.Text = progressText;
            Logger.Info(confirmationTitle + " started for " + folderLabel + ": " + folderPath);

            try
            {
                FolderCleanupResult result = await Task.Run(() => cleanupAction(folderPath));
                ProgressBar.IsIndeterminate = false;
                ProgressBar.Value = 100;

                string summary = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}: {1} deleted, {2} failed.",
                    summaryPrefix,
                    result.DeletedCount,
                    result.Failures.Count);
                StatusTextBlock.Text = summary;
                Logger.Info(confirmationTitle + " completed for " + folderLabel + ". " + summary);
                ShowFolderMaintenanceResult(confirmationTitle, summary, result.Failures);
            }
            catch (Exception ex)
            {
                ProgressBar.IsIndeterminate = false;
                StatusTextBlock.Text = confirmationTitle + " failed.";
                Logger.Error(confirmationTitle + " failed for " + folderPath + ".", ex);
                MessageBox.Show(
                    this,
                    "Could not complete " + actionDescription + ":\n\n" + ex.Message,
                    confirmationTitle + " error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                ProgressBar.IsIndeterminate = false;
                SetFolderMaintenanceActive(false);
            }
        }

        private static FolderCleanupResult DeleteCacheFilesInTree(string rootFolder)
        {
            int deletedCount = 0;
            var failures = new List<string>();
            List<string> cachePaths = GetFilesRecursively(rootFolder, IndexCacheFileName);
            foreach (string cachePath in cachePaths)
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(cachePath);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(cachePath, attributes & ~FileAttributes.ReadOnly);
                    }

                    File.Delete(cachePath);
                    deletedCount++;
                    Logger.Info("Deleted cache file: " + cachePath);
                }
                catch (Exception ex)
                {
                    failures.Add(cachePath + ": " + ex.Message);
                    Logger.Error("Could not delete cache file " + cachePath + ".", ex);
                }
            }

            return new FolderCleanupResult(deletedCount, failures);
        }

        private static FolderCleanupResult DeleteEmptySubfolders(string rootFolder)
        {
            int deletedCount = 0;
            var failures = new List<string>();
            DeleteEmptySubfoldersRecursive(Path.GetFullPath(rootFolder), true, ref deletedCount, failures);
            return new FolderCleanupResult(deletedCount, failures);
        }

        private static bool DeleteEmptySubfoldersRecursive(
            string directoryPath,
            bool isRoot,
            ref int deletedCount,
            List<string> failures)
        {
            bool hasEntries = false;
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(directoryPath))
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                    {
                        hasEntries = true;
                        continue;
                    }

                    if (!DeleteEmptySubfoldersRecursive(subDir, false, ref deletedCount, failures))
                    {
                        hasEntries = true;
                    }
                }

                if (!hasEntries && Directory.EnumerateFiles(directoryPath).Any())
                {
                    hasEntries = true;
                }
            }
            catch (Exception ex)
            {
                failures.Add(directoryPath + ": " + ex.Message);
                Logger.Error("Could not inspect folder " + directoryPath + ".", ex);
                return false;
            }

            if (isRoot || hasEntries)
            {
                return false;
            }

            try
            {
                Directory.Delete(directoryPath, false);
                deletedCount++;
                Logger.Info("Deleted empty folder: " + directoryPath);
                return true;
            }
            catch (Exception ex)
            {
                failures.Add(directoryPath + ": " + ex.Message);
                Logger.Error("Could not delete empty folder " + directoryPath + ".", ex);
                return false;
            }
        }

        private void DecreaseThreshold_Click(object sender, RoutedEventArgs e)
        {
            SetByteSimilarityThreshold(byteSimilarityThreshold - 1);
        }

        private void IncreaseThreshold_Click(object sender, RoutedEventArgs e)
        {
            SetByteSimilarityThreshold(byteSimilarityThreshold + 1);
        }

        private void DecreasePHashThreshold_Click(object sender, RoutedEventArgs e)
        {
            SetPerceptualSimilarityThreshold(perceptualSimilarityThreshold - 1);
        }

        private void IncreasePHashThreshold_Click(object sender, RoutedEventArgs e)
        {
            SetPerceptualSimilarityThreshold(perceptualSimilarityThreshold + 1);
        }

        private void SetByteSimilarityThreshold(int threshold)
        {
            int boundedThreshold = BoundSimilarityThreshold(threshold);
            if (boundedThreshold == byteSimilarityThreshold)
            {
                return;
            }

            byteSimilarityThreshold = boundedThreshold;
            ByteThresholdTextBlock.Text = byteSimilarityThreshold + "%";
            ThresholdsChanged();
        }

        private void SetPerceptualSimilarityThreshold(int threshold)
        {
            int boundedThreshold = BoundSimilarityThreshold(threshold);
            if (boundedThreshold == perceptualSimilarityThreshold)
            {
                return;
            }

            perceptualSimilarityThreshold = boundedThreshold;
            PHashThresholdTextBlock.Text = perceptualSimilarityThreshold + "%";
            ThresholdsChanged();
        }

        private static int BoundSimilarityThreshold(int threshold)
        {
            return Math.Max(
                MinimumPerceptualSimilarity,
                Math.Min(MaximumPerceptualSimilarity, threshold));
        }

        private void ThresholdsChanged()
        {
            UpdateThresholdControlState();
            ClearResults();
            StatusTextBlock.Text = "Similarity threshold changed. Start a new comparison to refresh the results.";
        }

        private void UpdateThresholdControlState()
        {
            bool compareImages = CompareImagesCheckBox.IsChecked == true;
            ByteSimilarityThresholdPanel.Visibility = compareImages
                ? Visibility.Visible
                : Visibility.Collapsed;
            PHashSimilarityThresholdPanel.Visibility = compareImages
                ? Visibility.Visible
                : Visibility.Collapsed;
            bool canAdjustThresholds = !isComparing && !isFolderMaintenanceRunning && compareImages;
            DecreaseByteThresholdButton.IsEnabled =
                canAdjustThresholds && byteSimilarityThreshold > MinimumPerceptualSimilarity;
            IncreaseByteThresholdButton.IsEnabled =
                canAdjustThresholds && byteSimilarityThreshold < MaximumPerceptualSimilarity;
            DecreasePHashThresholdButton.IsEnabled =
                canAdjustThresholds && perceptualSimilarityThreshold > MinimumPerceptualSimilarity;
            IncreasePHashThresholdButton.IsEnabled =
                canAdjustThresholds && perceptualSimilarityThreshold < MaximumPerceptualSimilarity;
        }

        private void MediaTypeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (Matches != null)
            {
                ClearResults();
                StatusTextBlock.Text = "Media selection changed. Start a new comparison to refresh the results.";
                UpdateThresholdControlState();
            }
        }

        private static string ChooseFolder(string description, string initialPath)
        {
            using (var dialog = new WinForms.FolderBrowserDialog())
            {
                dialog.Description = description;
                dialog.ShowNewFolderButton = true;
                if (Directory.Exists(initialPath))
                {
                    dialog.SelectedPath = initialPath;
                }

                return dialog.ShowDialog() == WinForms.DialogResult.OK ? dialog.SelectedPath : null;
            }
        }

        private async void Compare_Click(object sender, RoutedEventArgs e)
        {
            if (isComparing || isFolderMaintenanceRunning)
            {
                return;
            }

            string masterRoot = MasterFolderTextBox.Text;
            string currentRoot = CurrentFolderTextBox.Text;
            if (!Directory.Exists(masterRoot) || !Directory.Exists(currentRoot))
            {
                Logger.Warn("Comparison rejected: one or both selected folders do not exist.");
                MessageBox.Show(this, "Choose two existing folders before starting the comparison.",
                    "Folders required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool compareImages = CompareImagesCheckBox.IsChecked == true;
            bool compareVideos = CompareVideosCheckBox.IsChecked == true;
            if (!compareImages && !compareVideos)
            {
                Logger.Warn("Comparison rejected because no media types are selected.");
                MessageBox.Show(this, "Select Images, Videos, or both before starting the comparison.",
                    "Media types required", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (FoldersOverlap(masterRoot, currentRoot))
            {
                Logger.Warn("Comparison rejected because selected folders overlap. Master: "
                    + masterRoot + "; current: " + currentRoot);
                MessageBox.Show(this, "The selected folders must not be the same or contain one another. " +
                    "Choose separate master and current folders to protect your master files.",
                    "Folders overlap", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ClearResults();
            isComparing = true;
            isIndexing = false;
            isIndexingPaused = false;
            indexingPause.Set();
            CompareButton.IsEnabled = false;
            PauseIndexingButton.IsEnabled = false;
            SetPauseButtonIcon(false);
            SetFolderSelectionEnabled(false);
            CompareImagesCheckBox.IsEnabled = false;
            CompareVideosCheckBox.IsEnabled = false;
            UpdateThresholdControlState();
            DeleteButton.IsEnabled = false;
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Preparing media scan...";
            IndexingEtaTextBlock.Visibility = Visibility.Collapsed;
            IndexingEtaTextBlock.Text = string.Empty;
            ResetImageCounts();
            UpdateCacheStatus();
            Logger.Info("Comparison started. Master: " + masterRoot
                + "; current: " + currentRoot
                + "; compare images: " + compareImages
                + "; compare videos: " + compareVideos
                + "; byte threshold: " + byteSimilarityThreshold
                + "%; pHash threshold: " + perceptualSimilarityThreshold + "%.");

            var progress = new Progress<ScanProgress>(UpdateProgress);
            try
            {
                MatchScanResult foundMatches = await Task.Run(
                    () => FindMatches(
                        masterRoot,
                        currentRoot,
                        compareImages,
                        compareVideos,
                        byteSimilarityThreshold,
                        perceptualSimilarityThreshold,
                        indexingPause,
                        progress));

                foreach (ImageMatch match in foundMatches)
                {
                    Matches.Add(match);
                }

                ResultsCountTextBlock.Text = foundMatches.Count + (foundMatches.Count == 1 ? " match" : " matches");
                SetImageCount(
                    MasterImageCountTextBlock,
                    foundMatches.MasterImagesTotal,
                    foundMatches.CachedMasterImages,
                    foundMatches.ProcessedMasterImages);
                SetImageCount(
                    CurrentImageCountTextBlock,
                    foundMatches.CurrentImagesTotal,
                    foundMatches.CachedCurrentImages,
                    foundMatches.ProcessedCurrentImages);
                string unsupportedImageSummary = foundMatches.UnsupportedImages == 0
                    ? string.Empty
                    : " Some images could not be decoded; see the log for file paths.";
                StatusTextBlock.Text = foundMatches.Count == 0
                    ? "Comparison complete. No matches were found." + unsupportedImageSummary
                    : "Comparison complete. Exact file matches are selected; review similar image matches before selecting them."
                        + unsupportedImageSummary;
                UpdateCacheFileList(foundMatches.CacheFilePaths);
                Logger.Info("Comparison completed. Matches: " + foundMatches.Count
                    + "; master media files read from cache: " + foundMatches.CachedMasterImages
                    + "; master media files processed: " + foundMatches.ProcessedMasterImages
                    + "; current media files read from cache: " + foundMatches.CachedCurrentImages
                    + "; current media files processed: " + foundMatches.ProcessedCurrentImages
                    + "; unsupported images skipped: " + foundMatches.UnsupportedImages + ".");
                ProgressBar.Value = 100;
                DeleteButton.IsEnabled = foundMatches.Count > 0;
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = "Comparison failed.";
                Logger.Error("Comparison failed.", ex);
                MessageBox.Show(this, "The comparison could not be completed:\n\n" + ex.Message,
                    "Comparison error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                isComparing = false;
                isIndexing = false;
                isIndexingPaused = false;
                indexingPause.Set();
                CompareButton.IsEnabled = true;
                PauseIndexingButton.IsEnabled = false;
                SetPauseButtonIcon(false);
                SetFolderSelectionEnabled(true);
                CompareImagesCheckBox.IsEnabled = true;
                CompareVideosCheckBox.IsEnabled = true;
                UpdateThresholdControlState();
            }
        }

        private static MatchScanResult FindMatches(
            string masterRoot,
            string currentRoot,
            bool compareImages,
            bool compareVideos,
            int byteThreshold,
            int perceptualThreshold,
            ManualResetEventSlim indexingPause,
            IProgress<ScanProgress> progress)
        {
            List<string> masterFiles = GetMediaFiles(masterRoot, compareImages, compareVideos);
            List<string> currentFiles = GetMediaFiles(currentRoot, compareImages, compareVideos);
            int total = masterFiles.Count + currentFiles.Count;
            int completed = 0;
            int cachedMasterImages = 0;
            string masterCachePath = Path.Combine(masterRoot, IndexCacheFileName);
            string currentCachePath = Path.Combine(currentRoot, IndexCacheFileName);
            List<string> masterCachePaths;
            List<string> currentCachePaths;
            Dictionary<string, IndexedImage> cachedMasterImagesByPath =
                ReadIndexCache(masterRoot, out masterCachePaths);
            Dictionary<string, IndexedImage> cachedCurrentImagesByPath =
                ReadIndexCache(currentRoot, out currentCachePaths);
            var cachePaths = masterCachePaths.Concat(currentCachePaths).ToList();
            int masterImagesToProcess = masterFiles.Count(
                path => !IsImageCached(path, cachedMasterImagesByPath));
            int processedMasterImages = 0;
            int cachedCurrentImages = 0;
            int processedCurrentImages = 0;
            int unsupportedImages = 0;
            int comparisonImagesCompleted = 0;
            TimeSpan comparisonImageProcessingTime = TimeSpan.Zero;
            TimeSpan imageProcessingTime = TimeSpan.Zero;
            Logger.Info("Scan discovered " + masterFiles.Count + " master and "
                + currentFiles.Count + " current media files. Loaded "
                + cachedMasterImagesByPath.Count + " master and "
                + cachedCurrentImagesByPath.Count + " current cache records from "
                + cachePaths.Count + " cache file(s): " + string.Join("; ", cachePaths));
            progress.Report(new ScanProgress(
                completed,
                total,
                "Indexing master files",
                cachedMasterImages,
                processedMasterImages,
                cachedCurrentImages,
                processedCurrentImages,
                cachePaths,
                processedMasterImages,
                masterImagesToProcess,
                imageProcessingTime,
                comparisonImagesCompleted,
                currentFiles.Count,
                comparisonImageProcessingTime));

            var masterHashes = new Dictionary<string, IndexedImage>(StringComparer.Ordinal);
            var masterVideoHashes = new Dictionary<string, IndexedImage>(StringComparer.Ordinal);
            var masterPerceptualHashes = new List<IndexedImage>();
            var masterPerceptualHashesByHash = new Dictionary<ulong, List<IndexedImage>>();
            foreach (string path in masterFiles)
            {
                indexingPause.Wait();
                var fileInfo = new FileInfo(path);
                IndexedImage cachedImage;
                IndexedImage masterImage;
                if (cachedMasterImagesByPath.TryGetValue(Path.GetFullPath(path), out cachedImage)
                    && cachedImage.FileLength == fileInfo.Length
                    && cachedImage.LastWriteTimeUtcTicks == fileInfo.LastWriteTimeUtc.Ticks)
                {
                    masterImage = new IndexedImage(
                        path,
                        cachedImage.ContentHash,
                        cachedImage.PerceptualHash,
                        fileInfo.Length,
                        fileInfo.LastWriteTimeUtc.Ticks);
                    cachedMasterImages++;
                }
                else
                {
                    Logger.Info("Processing master file: " + path
                        + (cachedImage == null ? " (not cached)." : " (cache entry stale)."));
                    Stopwatch imageProcessingStopwatch = Stopwatch.StartNew();
                    string hash = GetFileHash(path);
                    ulong perceptualHash = 0;
                    if (!IsVideoFile(path) && !TryGetPerceptualHash(path, out perceptualHash))
                    {
                        unsupportedImages++;
                        completed++;
                        progress.Report(new ScanProgress(
                            completed,
                            total,
                            "Indexing master files",
                            cachedMasterImages,
                            processedMasterImages,
                            cachedCurrentImages,
                            processedCurrentImages,
                            cachePaths,
                            processedMasterImages,
                            masterImagesToProcess,
                            imageProcessingTime,
                            comparisonImagesCompleted,
                            currentFiles.Count,
                            comparisonImageProcessingTime));
                        continue;
                    }

                    masterImage = new IndexedImage(
                        path,
                        hash,
                        perceptualHash,
                        fileInfo.Length,
                        fileInfo.LastWriteTimeUtc.Ticks);
                    AppendIndexCache(masterCachePath, masterImage);
                    imageProcessingStopwatch.Stop();
                    imageProcessingTime += imageProcessingStopwatch.Elapsed;
                    processedMasterImages++;
                }

                if (IsVideoFile(path))
                {
                    if (!masterVideoHashes.ContainsKey(masterImage.ContentHash))
                    {
                        masterVideoHashes.Add(masterImage.ContentHash, masterImage);
                    }
                }
                else
                {
                    if (!masterHashes.ContainsKey(masterImage.ContentHash))
                    {
                        masterHashes.Add(masterImage.ContentHash, masterImage);
                    }

                    masterPerceptualHashes.Add(masterImage);
                    List<IndexedImage> matchingPerceptualHashes;
                    if (!masterPerceptualHashesByHash.TryGetValue(
                        masterImage.PerceptualHash,
                        out matchingPerceptualHashes))
                    {
                        matchingPerceptualHashes = new List<IndexedImage>();
                        masterPerceptualHashesByHash.Add(
                            masterImage.PerceptualHash,
                            matchingPerceptualHashes);
                    }

                    matchingPerceptualHashes.Add(masterImage);
                }

                completed++;
                progress.Report(new ScanProgress(
                    completed,
                    total,
                    "Indexing master files",
                    cachedMasterImages,
                    processedMasterImages,
                    cachedCurrentImages,
                    processedCurrentImages,
                    cachePaths,
                    processedMasterImages,
                    masterImagesToProcess,
                    imageProcessingTime,
                    comparisonImagesCompleted,
                    currentFiles.Count,
                    comparisonImageProcessingTime));
            }

            Logger.Info("Master indexing finished. Cache hits: " + cachedMasterImages
                + "; newly processed: " + processedMasterImages + ".");
            var matches = new List<ImageMatch>();
            foreach (string currentPath in currentFiles)
            {
                Stopwatch comparisonStopwatch = Stopwatch.StartNew();
                var currentFileInfo = new FileInfo(currentPath);
                IndexedImage cachedCurrentImage;
                IndexedImage currentImage;
                if (cachedCurrentImagesByPath.TryGetValue(Path.GetFullPath(currentPath), out cachedCurrentImage)
                    && cachedCurrentImage.FileLength == currentFileInfo.Length
                    && cachedCurrentImage.LastWriteTimeUtcTicks == currentFileInfo.LastWriteTimeUtc.Ticks)
                {
                    currentImage = new IndexedImage(
                        currentPath,
                        cachedCurrentImage.ContentHash,
                        cachedCurrentImage.PerceptualHash,
                        currentFileInfo.Length,
                        currentFileInfo.LastWriteTimeUtc.Ticks);
                    cachedCurrentImages++;
                }
                else
                {
                    Logger.Info("Processing current file: " + currentPath
                        + (cachedCurrentImage == null ? " (not cached)." : " (cache entry stale)."));
                    string hash = GetFileHash(currentPath);
                    ulong perceptualHash = 0;
                    if (!IsVideoFile(currentPath) && !TryGetPerceptualHash(currentPath, out perceptualHash))
                    {
                        unsupportedImages++;
                        completed++;
                        progress.Report(new ScanProgress(
                            completed,
                            total,
                            ComparingImagesStage,
                            cachedMasterImages,
                            processedMasterImages,
                            cachedCurrentImages,
                            processedCurrentImages,
                            cachePaths,
                            processedMasterImages,
                            masterImagesToProcess,
                            imageProcessingTime,
                            comparisonImagesCompleted,
                            currentFiles.Count,
                            comparisonImageProcessingTime));
                        continue;
                    }

                    currentImage = new IndexedImage(
                        currentPath,
                        hash,
                        perceptualHash,
                        currentFileInfo.Length,
                        currentFileInfo.LastWriteTimeUtc.Ticks);
                    AppendIndexCache(currentCachePath, currentImage);
                    processedCurrentImages++;
                }

                IndexedImage exactMaster;
                bool isVideo = IsVideoFile(currentPath);
                bool hasExactMaster;
                if (isVideo)
                {
                    hasExactMaster = masterVideoHashes.TryGetValue(currentImage.ContentHash, out exactMaster)
                        && exactMaster.FileLength == currentImage.FileLength;
                }
                else
                {
                    hasExactMaster = masterHashes.TryGetValue(currentImage.ContentHash, out exactMaster)
                        && FilesAreIdentical(exactMaster.Path, currentPath);
                }

                if (hasExactMaster)
                {
                    if (!TryAddImageMatch(
                        matches,
                        exactMaster,
                        currentImage,
                        true,
                        100,
                        100,
                        byteThreshold,
                        perceptualThreshold,
                        isVideo))
                    {
                        unsupportedImages++;
                    }
                }
                else if (!isVideo)
                {
                    IndexedImage bestMaster = null;
                    int bestPerceptualSimilarity = -1;
                    double bestByteSimilarity = -1;
                    IEnumerable<IndexedImage> candidates = masterPerceptualHashes;
                    if (perceptualThreshold == MaximumPerceptualSimilarity)
                    {
                        List<IndexedImage> exactPerceptualMatches;
                        candidates = masterPerceptualHashesByHash.TryGetValue(
                            currentImage.PerceptualHash,
                            out exactPerceptualMatches)
                            ? exactPerceptualMatches
                            : Enumerable.Empty<IndexedImage>();
                    }

                    long currentLength = currentFileInfo.Length;
                    foreach (IndexedImage candidate in candidates)
                    {
                        int perceptualSimilarity =
                            GetPerceptualHashSimilarity(candidate.PerceptualHash, currentImage.PerceptualHash);
                        if (perceptualSimilarity < perceptualThreshold)
                        {
                            continue;
                        }

                        double byteSimilarity = GetByteSimilarity(
                            candidate.Path,
                            candidate.FileLength,
                            currentPath,
                            currentLength,
                            byteThreshold);
                        if (byteSimilarity >= byteThreshold
                            && (perceptualSimilarity > bestPerceptualSimilarity
                                || (perceptualSimilarity == bestPerceptualSimilarity
                                    && byteSimilarity > bestByteSimilarity)))
                        {
                            bestPerceptualSimilarity = perceptualSimilarity;
                            bestByteSimilarity = byteSimilarity;
                            bestMaster = candidate;
                        }
                    }

                    if (bestMaster != null)
                    {
                        if (!TryAddImageMatch(
                            matches,
                            bestMaster,
                            currentImage,
                            false,
                            bestByteSimilarity,
                            bestPerceptualSimilarity,
                            byteThreshold,
                            perceptualThreshold,
                            false))
                        {
                            unsupportedImages++;
                        }
                    }
                }

                comparisonStopwatch.Stop();
                comparisonImagesCompleted++;
                comparisonImageProcessingTime += comparisonStopwatch.Elapsed;
                completed++;
                progress.Report(new ScanProgress(
                    completed,
                    total,
                    ComparingImagesStage,
                    cachedMasterImages,
                    processedMasterImages,
                    cachedCurrentImages,
                    processedCurrentImages,
                    cachePaths,
                    processedMasterImages,
                    masterImagesToProcess,
                    imageProcessingTime,
                    comparisonImagesCompleted,
                    currentFiles.Count,
                    comparisonImageProcessingTime));
            }

            return new MatchScanResult(
                matches,
                cachedMasterImages,
                processedMasterImages,
                cachedCurrentImages,
                processedCurrentImages,
                cachePaths,
                unsupportedImages,
                masterFiles.Count,
                currentFiles.Count);
        }

        private static Dictionary<string, IndexedImage> ReadIndexCache(
            string root,
            out List<string> cachePaths)
        {
            var cachedImages = new Dictionary<string, IndexedImage>(StringComparer.OrdinalIgnoreCase);
            cachePaths = GetFilesRecursively(root, IndexCacheFileName);
            foreach (string cachePath in cachePaths)
            {
                var cacheFileImages = new Dictionary<string, IndexedImage>(StringComparer.OrdinalIgnoreCase);
                bool hasDuplicateRecords = false;
                foreach (string line in File.ReadLines(cachePath))
                {
                    string[] fields = line.Split('|');
                    if (fields.Length != 5)
                    {
                        continue;
                    }

                    try
                    {
                        string path = Encoding.UTF8.GetString(Convert.FromBase64String(fields[0]));
                        long fileLength = long.Parse(fields[1], CultureInfo.InvariantCulture);
                        long lastWriteTimeUtcTicks = long.Parse(fields[2], CultureInfo.InvariantCulture);
                        ulong perceptualHash = ulong.Parse(fields[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        if (fileLength < 0 || fields[3].Length != 64 || fields[3].Any(character => !Uri.IsHexDigit(character)))
                        {
                            continue;
                        }

                        string fullPath = Path.GetFullPath(path);
                        var cachedImage = new IndexedImage(
                            path,
                            fields[3],
                            perceptualHash,
                            fileLength,
                            lastWriteTimeUtcTicks);
                        if (cacheFileImages.ContainsKey(fullPath))
                        {
                            hasDuplicateRecords = true;
                        }

                        cacheFileImages[fullPath] = cachedImage;
                        cachedImages[fullPath] = cachedImage;
                    }
                    catch (FormatException)
                    {
                        // Invalid cache records are ignored and recalculated during this scan.
                    }
                    catch (ArgumentException)
                    {
                        // Invalid cache paths are ignored and recalculated during this scan.
                    }
                    catch (OverflowException)
                    {
                        // Out-of-range cache values are ignored and recalculated during this scan.
                    }
                }

                if (hasDuplicateRecords)
                {
                    CompactIndexCache(cachePath, cacheFileImages);
                }
            }

            return cachedImages;
        }

        private static void CompactIndexCache(
            string cachePath,
            IDictionary<string, IndexedImage> cachedImages)
        {
            string temporaryPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(
                    temporaryPath,
                    cachedImages.Values.Select(FormatIndexCacheRecord),
                    new UTF8Encoding(false));
                File.Replace(temporaryPath, cachePath, null);
                Logger.Info("Compacted duplicate records in index cache: " + cachePath);
            }
            catch (IOException ex)
            {
                Logger.Warn("Could not compact duplicate records in index cache: " + cachePath, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.Warn("Could not compact duplicate records in index cache: " + cachePath, ex);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    try
                    {
                        File.Delete(temporaryPath);
                    }
                    catch (IOException ex)
                    {
                        Logger.Warn("Could not remove temporary index cache file: " + temporaryPath, ex);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        Logger.Warn("Could not remove temporary index cache file: " + temporaryPath, ex);
                    }
                }
            }
        }

        private static bool IsImageCached(string path, IDictionary<string, IndexedImage> cachedImages)
        {
            IndexedImage cachedImage;
            if (!cachedImages.TryGetValue(Path.GetFullPath(path), out cachedImage))
            {
                return false;
            }

            var fileInfo = new FileInfo(path);
            return cachedImage.FileLength == fileInfo.Length
                && cachedImage.LastWriteTimeUtcTicks == fileInfo.LastWriteTimeUtc.Ticks;
        }

        private static void AppendIndexCache(string cachePath, IndexedImage image)
        {
            string record = FormatIndexCacheRecord(image)
                + Environment.NewLine;
            byte[] bytes = Encoding.UTF8.GetBytes(record);
            using (var stream = new FileStream(cachePath, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }

        private static string FormatIndexCacheRecord(IndexedImage image)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFullPath(image.Path)))
                + "|" + image.FileLength.ToString(CultureInfo.InvariantCulture)
                + "|" + image.LastWriteTimeUtcTicks.ToString(CultureInfo.InvariantCulture)
                + "|" + image.ContentHash
                + "|" + image.PerceptualHash.ToString("X16", CultureInfo.InvariantCulture);
        }

        private static void RemoveIndexCacheEntries(string root, IEnumerable<string> imagePaths)
        {
            var fullImagePaths = new HashSet<string>(
                imagePaths.Select(Path.GetFullPath),
                StringComparer.OrdinalIgnoreCase);
            if (fullImagePaths.Count == 0)
            {
                return;
            }

            List<string> cachePaths = GetFilesRecursively(root, IndexCacheFileName);
            foreach (string cachePath in cachePaths)
            {
                List<string> lines = File.ReadAllLines(cachePath).ToList();
                List<string> retainedLines = lines
                    .Where(line => !IsCacheEntryForPath(line, fullImagePaths))
                    .ToList();
                if (retainedLines.Count == lines.Count)
                {
                    continue;
                }

                if (retainedLines.Count == 0)
                {
                    File.Delete(cachePath);
                    continue;
                }

                string temporaryPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllLines(temporaryPath, retainedLines, new UTF8Encoding(false));
                    File.Replace(temporaryPath, cachePath, null);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
            }
        }

        private static bool IsCacheEntryForPath(string line, ISet<string> fullImagePaths)
        {
            string[] fields = line.Split('|');
            if (fields.Length != 5)
            {
                return false;
            }

            try
            {
                string cachedPath = Encoding.UTF8.GetString(Convert.FromBase64String(fields[0]));
                return fullImagePaths.Contains(Path.GetFullPath(cachedPath));
            }
            catch (FormatException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static List<string> GetMediaFiles(string root, bool includeImages, bool includeVideos)
        {
            return GetFilesRecursively(root, "*")
                .Where(path => (includeImages && ImageExtensions.Contains(Path.GetExtension(path)))
                    || (includeVideos && IsVideoFile(path)))
                .ToList();
        }

        private static List<string> GetFilesRecursively(string root, string searchPattern)
        {
            string rootPath = Path.GetFullPath(root);
            var files = new List<string>();
            var directories = new Stack<string>();
            directories.Push(rootPath);

            while (directories.Count > 0)
            {
                string directory = directories.Pop();
                bool isRoot = string.Equals(directory, rootPath, StringComparison.OrdinalIgnoreCase);
                try
                {
                    files.AddRange(Directory.GetFiles(
                        directory,
                        searchPattern,
                        System.IO.SearchOption.TopDirectoryOnly));
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (isRoot)
                    {
                        throw;
                    }

                    Logger.Warn("Skipping inaccessible directory while scanning: " + directory, ex);
                    continue;
                }
                catch (IOException ex)
                {
                    if (isRoot)
                    {
                        throw;
                    }

                    Logger.Warn("Skipping unavailable directory while scanning: " + directory, ex);
                    continue;
                }

                try
                {
                    foreach (string childDirectory in Directory.GetDirectories(
                        directory,
                        "*",
                        System.IO.SearchOption.TopDirectoryOnly))
                    {
                        if (!string.Equals(
                            Path.GetFileName(childDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                            "$RECYCLE.BIN",
                            StringComparison.OrdinalIgnoreCase))
                        {
                            directories.Push(childDirectory);
                        }
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (isRoot)
                    {
                        throw;
                    }

                    Logger.Warn("Skipping inaccessible subdirectories while scanning: " + directory, ex);
                }
                catch (IOException ex)
                {
                    if (isRoot)
                    {
                        throw;
                    }

                    Logger.Warn("Skipping unavailable subdirectories while scanning: " + directory, ex);
                }
            }

            return files;
        }

        private static bool IsVideoFile(string path)
        {
            return VideoExtensions.Contains(Path.GetExtension(path));
        }

        private static string GetFileHash(string path)
        {
            using (var sha256 = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] hash = sha256.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", string.Empty);
            }
        }

        private static ulong GetPerceptualHash(string path)
        {
            try
            {
                return ComputePerceptualHash(path);
            }
            catch (Exception ex)
            {
                Logger.Error("Could not calculate perceptual hash for image: " + path, ex);
                throw;
            }
        }

        private static bool TryGetPerceptualHash(string path, out ulong perceptualHash)
        {
            try
            {
                perceptualHash = ComputePerceptualHash(path);
                return true;
            }
            catch (NotSupportedException ex)
            {
                perceptualHash = 0;
                Logger.Warn("Skipping image because Windows has no suitable imaging decoder: " + path, ex);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Error("Could not calculate perceptual hash for image: " + path, ex);
                throw;
            }
        }

        private static bool TryAddImageMatch(
            IList<ImageMatch> matches,
            IndexedImage masterImage,
            IndexedImage currentImage,
            bool isExactFileMatch,
            double byteSimilarity,
            int perceptualHashSimilarity,
            int byteThreshold,
            int perceptualThreshold,
            bool isVideo)
        {
            try
            {
                matches.Add(new ImageMatch(
                    masterImage,
                    currentImage,
                    isExactFileMatch,
                    byteSimilarity,
                    perceptualHashSimilarity,
                    byteThreshold,
                    perceptualThreshold,
                    isVideo));
                return true;
            }
            catch (NotSupportedException ex)
            {
                Logger.Warn(
                    "Skipping match because Windows has no suitable imaging decoder for "
                        + masterImage.Path + " or " + currentImage.Path + ".",
                    ex);
                return false;
            }
        }

        private static ulong ComputePerceptualHash(string path)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(Path.GetFullPath(path));
            image.DecodePixelWidth = PerceptualHashSize;
            image.DecodePixelHeight = PerceptualHashSize;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();

            var grayscale = new FormatConvertedBitmap(
                image,
                System.Windows.Media.PixelFormats.Gray8,
                null,
                0);
            byte[] pixels = new byte[PerceptualHashSize * PerceptualHashSize];
            grayscale.CopyPixels(pixels, PerceptualHashSize, 0);

            var coefficients = new double[LowFrequencySize, LowFrequencySize];
            var acCoefficients = new double[PerceptualHashBitCount - 1];
            int acIndex = 0;
            for (int verticalFrequency = 0; verticalFrequency < LowFrequencySize; verticalFrequency++)
            {
                for (int horizontalFrequency = 0; horizontalFrequency < LowFrequencySize; horizontalFrequency++)
                {
                    double coefficient = 0;
                    for (int y = 0; y < PerceptualHashSize; y++)
                    {
                        double verticalCosine = DctCosines[y, verticalFrequency];
                        int rowOffset = y * PerceptualHashSize;
                        for (int x = 0; x < PerceptualHashSize; x++)
                        {
                            coefficient += pixels[rowOffset + x]
                                * verticalCosine
                                * DctCosines[x, horizontalFrequency];
                        }
                    }

                    double verticalScale = verticalFrequency == 0
                        ? 1.0 / Math.Sqrt(PerceptualHashSize)
                        : Math.Sqrt(2.0 / PerceptualHashSize);
                    double horizontalScale = horizontalFrequency == 0
                        ? 1.0 / Math.Sqrt(PerceptualHashSize)
                        : Math.Sqrt(2.0 / PerceptualHashSize);
                    coefficient *= verticalScale * horizontalScale;
                    coefficients[verticalFrequency, horizontalFrequency] = coefficient;
                    if (verticalFrequency != 0 || horizontalFrequency != 0)
                    {
                        acCoefficients[acIndex++] = coefficient;
                    }
                }
            }

            Array.Sort(acCoefficients);
            double median = acCoefficients[acCoefficients.Length / 2];
            ulong hash = 0;
            int bitIndex = 0;
            for (int verticalFrequency = 0; verticalFrequency < LowFrequencySize; verticalFrequency++)
            {
                for (int horizontalFrequency = 0; horizontalFrequency < LowFrequencySize; horizontalFrequency++)
                {
                    if (coefficients[verticalFrequency, horizontalFrequency] > median)
                    {
                        hash |= 1UL << bitIndex;
                    }

                    bitIndex++;
                }
            }

            return hash;
        }

        private static double[,] CreateDctCosines()
        {
            var cosines = new double[PerceptualHashSize, LowFrequencySize];
            for (int pixel = 0; pixel < PerceptualHashSize; pixel++)
            {
                for (int frequency = 0; frequency < LowFrequencySize; frequency++)
                {
                    cosines[pixel, frequency] = Math.Cos(
                        ((2 * pixel + 1) * frequency * Math.PI) / (2 * PerceptualHashSize));
                }
            }

            return cosines;
        }

        private static int GetPerceptualHashSimilarity(ulong first, ulong second)
        {
            ulong difference = first ^ second;
            int differingBits = 0;
            while (difference != 0)
            {
                difference &= difference - 1;
                differingBits++;
            }

            return (int)Math.Round(
                (PerceptualHashBitCount - differingBits) * 100.0 / PerceptualHashBitCount);
        }

        private static double GetByteSimilarity(
            string firstPath,
            long firstLength,
            string secondPath,
            long secondLength,
            int threshold)
        {
            long denominator = Math.Max(firstLength, secondLength);
            if (denominator == 0)
            {
                return 100;
            }

            long comparableLength = Math.Min(firstLength, secondLength);
            long requiredMatches = (long)Math.Ceiling(denominator * threshold / 100.0);
            if (comparableLength < requiredMatches)
            {
                return -1;
            }

            long matchingBytes = 0;
            using (FileStream first = File.OpenRead(firstPath))
            using (FileStream second = File.OpenRead(secondPath))
            {
                byte[] firstBuffer = new byte[65536];
                byte[] secondBuffer = new byte[65536];
                long comparedBytes = 0;
                while (comparedBytes < comparableLength)
                {
                    int bytesToRead = (int)Math.Min(firstBuffer.Length, comparableLength - comparedBytes);
                    int firstRead = first.Read(firstBuffer, 0, bytesToRead);
                    int secondRead = second.Read(secondBuffer, 0, bytesToRead);
                    if (firstRead != bytesToRead || secondRead != bytesToRead)
                    {
                        throw new IOException("An image file changed while its byte similarity was being calculated.");
                    }

                    for (int i = 0; i < bytesToRead; i++)
                    {
                        if (firstBuffer[i] == secondBuffer[i])
                        {
                            matchingBytes++;
                        }
                    }

                    comparedBytes += bytesToRead;
                    if (matchingBytes + comparableLength - comparedBytes < requiredMatches)
                    {
                        return -1;
                    }
                }
            }

            return matchingBytes * 100.0 / denominator;
        }

        private static bool FilesAreIdentical(string firstPath, string secondPath)
        {
            if (new FileInfo(firstPath).Length != new FileInfo(secondPath).Length)
            {
                return false;
            }

            using (FileStream first = File.OpenRead(firstPath))
            using (FileStream second = File.OpenRead(secondPath))
            {
                byte[] firstBuffer = new byte[65536];
                byte[] secondBuffer = new byte[65536];
                while (true)
                {
                    int firstRead = first.Read(firstBuffer, 0, firstBuffer.Length);
                    int secondRead = second.Read(secondBuffer, 0, secondBuffer.Length);
                    if (firstRead != secondRead)
                    {
                        return false;
                    }

                    if (firstRead == 0)
                    {
                        return true;
                    }

                    for (int i = 0; i < firstRead; i++)
                    {
                        if (firstBuffer[i] != secondBuffer[i])
                        {
                            return false;
                        }
                    }
                }
            }
        }

        private static bool FoldersOverlap(string first, string second)
        {
            string firstPath = EnsureTrailingSeparator(Path.GetFullPath(first));
            string secondPath = EnsureTrailingSeparator(Path.GetFullPath(second));
            return firstPath.StartsWith(secondPath, StringComparison.OrdinalIgnoreCase)
                || secondPath.StartsWith(firstPath, StringComparison.OrdinalIgnoreCase);
        }

        private static string EnsureTrailingSeparator(string path)
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
        }

        private void UpdateProgress(ScanProgress progress)
        {
            SetImageCount(
                MasterImageCountTextBlock,
                progress.Total - progress.ComparisonImagesTotal,
                progress.CachedMasterImages,
                progress.ProcessedMasterImages);
            SetImageCount(
                CurrentImageCountTextBlock,
                progress.ComparisonImagesTotal,
                progress.CachedCurrentImages,
                progress.ProcessedCurrentImages);
            isIndexing = progress.Stage == "Indexing master files";
            PauseIndexingButton.IsEnabled = isComparing && isIndexing;
            bool isEstimating = isIndexing || progress.Stage == ComparingImagesStage;
            if (isEstimating)
            {
                IndexingEtaTextBlock.Visibility = Visibility.Visible;
                UpdateEtaEstimate(
                    progress.Stage,
                    isIndexing ? progress.ProcessingImagesCompleted : progress.ComparisonImagesCompleted,
                    isIndexing ? progress.ProcessingImagesTotal : progress.ComparisonImagesTotal,
                    isIndexing ? progress.ImageProcessingTime : progress.ComparisonImageProcessingTime);
            }
            else
            {
                IndexingEtaTextBlock.Visibility = Visibility.Collapsed;
                IndexingEtaTextBlock.Text = string.Empty;
            }
            ProgressBar.Value = progress.Total == 0 ? 100 : progress.Completed * 100.0 / progress.Total;
            StatusTextBlock.Text = (isIndexingPaused ? "Indexing paused. " : string.Empty)
                + progress.Stage;
            UpdateCacheStatus();
            UpdateCacheFileList(progress.CacheFilePaths);
        }

        private static void SetImageCount(TextBlock textBlock, int total, int cached, int processed)
        {
            textBlock.Text = "Total: " + total + Environment.NewLine
                + "From cache: " + cached + " | Processed: " + processed;
            textBlock.ToolTip = "Total media files: " + total
                + Environment.NewLine + "Read from cache: " + cached
                + Environment.NewLine + "Processed this scan: " + processed;
        }

        private void ResetImageCounts()
        {
            MasterImageCountTextBlock.Text = "Not scanned";
            MasterImageCountTextBlock.ToolTip = "Master media files: total discovered, read from cache, and processed this scan.";
            CurrentImageCountTextBlock.Text = "Not scanned";
            CurrentImageCountTextBlock.ToolTip = "Current media files: total discovered, read from cache, and processed this scan.";
        }

        private void UpdateEtaEstimate(string stage, int processed, int toProcess, TimeSpan processingTime)
        {
            if (!string.Equals(etaEstimateStage, stage, StringComparison.Ordinal))
            {
                etaEstimateStage = stage;
                nextEtaAverageUpdate = EtaAverageUpdateInterval;
                etaAverageSecondsPerImage = null;
            }

            if (processed == 0)
            {
                etaAverageSecondsPerImage = null;
            }
            else if (processed >= nextEtaAverageUpdate || processed >= toProcess)
            {
                etaAverageSecondsPerImage = processingTime.TotalSeconds / processed;
                nextEtaAverageUpdate = ((processed / EtaAverageUpdateInterval) + 1)
                    * EtaAverageUpdateInterval;
            }

            string averageText = etaAverageSecondsPerImage.HasValue
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "Avg: {0:0.00}s/file",
                    etaAverageSecondsPerImage.Value)
                : "Avg: calculating...";

            if (toProcess <= processed)
            {
                IndexingEtaTextBlock.Text = "ETA: 0s remaining | " + averageText;
                return;
            }

            if (!etaAverageSecondsPerImage.HasValue)
            {
                IndexingEtaTextBlock.Text = "ETA: calculating... | " + averageText;
                return;
            }

            double secondsRemaining = etaAverageSecondsPerImage.Value * (toProcess - processed);
            TimeSpan remaining = TimeSpan.FromSeconds(Math.Ceiling(secondsRemaining));
            string estimate;
            if (remaining.TotalHours >= 1)
            {
                estimate = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}h {1}m {2}s",
                    (int)remaining.TotalHours,
                    remaining.Minutes,
                    remaining.Seconds);
            }
            else if (remaining.TotalMinutes >= 1)
            {
                estimate = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}m {1}s",
                    remaining.Minutes,
                    remaining.Seconds);
            }
            else
            {
                estimate = remaining.Seconds + "s";
            }

            IndexingEtaTextBlock.Text = "ETA: ~" + estimate + " remaining | " + averageText;
        }

        private void UpdateCacheStatus()
        {
            string masterRoot = MasterFolderTextBox.Text;
            string currentRoot = CurrentFolderTextBox.Text;
            string masterCachePath = string.IsNullOrWhiteSpace(masterRoot)
                ? null
                : Path.Combine(masterRoot, IndexCacheFileName);
            string currentCachePath = string.IsNullOrWhiteSpace(currentRoot)
                ? null
                : Path.Combine(currentRoot, IndexCacheFileName);
            CacheStatusTextBlock.Text = "Master media cache: "
                + (masterCachePath ?? "choose a master folder")
                + "; current media cache: " + (currentCachePath ?? "choose a current folder")
                + ". Each folder and its subfolders are searched.";
            CacheStatusTextBlock.ToolTip = "Master: " + (masterCachePath ?? "not selected")
                + Environment.NewLine + "Current: " + (currentCachePath ?? "not selected");
        }

        private void UpdateCacheFileList(IEnumerable<string> cachePaths)
        {
            List<string> paths = cachePaths.ToList();
            CacheFilesTextBlock.Text = paths.Count == 0
                ? "No existing cache files were found."
                : "Cache files searched:" + Environment.NewLine + string.Join(Environment.NewLine, paths);
            CacheFilesScrollViewer.Visibility = Visibility.Visible;
        }

        private void SetPauseButtonIcon(bool showResumeIcon)
        {
            PauseIndexingIcon.Data = System.Windows.Media.Geometry.Parse(showResumeIcon
                ? "M 2,1 L 10,6 L 2,11 Z"
                : "M 2,1 H 5 V 11 H 2 Z M 7,1 H 10 V 11 H 7 Z");
            PauseIndexingButton.ToolTip = showResumeIcon ? "Resume indexing" : "Pause indexing";
            System.Windows.Automation.AutomationProperties.SetName(
                PauseIndexingButton,
                showResumeIcon ? "Resume indexing" : "Pause indexing");
        }

        private void PauseIndexing_Click(object sender, RoutedEventArgs e)
        {
            if (!isComparing || !isIndexing)
            {
                return;
            }

            isIndexingPaused = !isIndexingPaused;
            if (isIndexingPaused)
            {
                indexingPause.Reset();
                SetPauseButtonIcon(true);
                StatusTextBlock.Text = "Indexing paused. " + StatusTextBlock.Text;
                Logger.Info("Master indexing paused.");
            }
            else
            {
                indexingPause.Set();
                SetPauseButtonIcon(false);
                StatusTextBlock.Text = StatusTextBlock.Text.Replace("Indexing paused. ", string.Empty);
                Logger.Info("Master indexing resumed.");
            }
        }

        private async void DeleteSelected_Click(object sender, RoutedEventArgs e)
        {
            if (isComparing || isFolderMaintenanceRunning)
            {
                return;
            }

            List<ImageMatch> selected = Matches.Where(match => match.IsSelected).ToList();
            if (selected.Count == 0)
            {
                MessageBox.Show(this, "Select at least one current-folder copy to send to the Recycle Bin.",
                    "Nothing selected", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBoxResult confirmation = MessageBox.Show(this,
                "Send " + selected.Count + (selected.Count == 1 ? " selected file" : " selected files") +
                " from the current folder to the Recycle Bin?\n\nMaster files will not be changed.",
                "Confirm recycle", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirmation != MessageBoxResult.Yes)
            {
                Logger.Info("Recycle operation cancelled by user.");
                return;
            }

            string currentRoot = EnsureTrailingSeparator(Path.GetFullPath(CurrentFolderTextBox.Text));
            string currentFolder = CurrentFolderTextBox.Text;
            Logger.Info("Recycle operation started for " + selected.Count + " selected media file(s).");
            DeleteButton.IsEnabled = false;
            CompareButton.IsEnabled = false;
            SetFolderSelectionEnabled(false);
            CompareImagesCheckBox.IsEnabled = false;
            CompareVideosCheckBox.IsEnabled = false;
            ProgressBar.IsIndeterminate = false;
            ProgressBar.Minimum = 0;
            ProgressBar.Maximum = selected.Count;
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Sending selected files to the Recycle Bin...";
            var progress = new Progress<int>(completed =>
            {
                ProgressBar.Value = completed;
                StatusTextBlock.Text = "Sending selected files to the Recycle Bin: "
                    + completed + " of " + selected.Count + "...";
            });
            var recycledMatchProgress = new Progress<ImageMatch>(match =>
            {
                Matches.Remove(match);
                ResultsCountTextBlock.Text = Matches.Count + (Matches.Count == 1 ? " match" : " matches");
            });

            try
            {
                RecycleOperationResult result = await Task.Run(
                    () => RecycleSelectedImages(
                        selected,
                        currentRoot,
                        currentFolder,
                        progress,
                        recycledMatchProgress));
                foreach (ImageMatch match in result.RecycledMatches)
                {
                    Matches.Remove(match);
                }

                ResultsCountTextBlock.Text = Matches.Count + (Matches.Count == 1 ? " match" : " matches");
                ProgressBar.Maximum = 100;
                ProgressBar.Value = 100;
                StatusTextBlock.Text = result.RecycledMatches.Count + (result.RecycledMatches.Count == 1
                    ? " selected copy sent to the Recycle Bin."
                    : " selected copies sent to the Recycle Bin.")
                    + " Total size: " + FormatRecycledSize(result.RecycledBytes) + "."
                    + (result.CacheCleanupFailures.Count == 0
                        ? string.Empty
                        : " Cache cleanup failed for " + result.CacheCleanupFailures.Count + " recycled file(s).");
                Logger.Info("Recycle operation finished. Recycled: " + result.RecycledMatches.Count
                    + "; total size: " + result.RecycledBytes + " bytes"
                    + "; recycle failures: " + result.Failures.Count
                    + "; cache cleanup failures: " + result.CacheCleanupFailures.Count + ".");

                if (result.Failures.Count > 0 || result.CacheCleanupFailures.Count > 0)
                {
                    var details = new List<string>();
                    if (result.Failures.Count > 0)
                    {
                        details.Add("Could not recycle " + result.Failures.Count + " file(s):");
                        details.AddRange(result.Failures.Take(10));
                        if (result.Failures.Count > 10)
                        {
                            details.Add("...and " + (result.Failures.Count - 10) + " more.");
                        }
                    }

                    if (result.CacheCleanupFailures.Count > 0)
                    {
                        details.Add("Recycled, but could not clean up cache entries for "
                            + result.CacheCleanupFailures.Count + " file(s):");
                        details.AddRange(result.CacheCleanupFailures.Take(10));
                        if (result.CacheCleanupFailures.Count > 10)
                        {
                            details.Add("...and " + (result.CacheCleanupFailures.Count - 10) + " more.");
                        }
                    }

                    MessageBox.Show(this,
                        result.RecycledMatches.Count + " file(s) sent to the Recycle Bin.\n\n"
                            + "Total size: " + FormatRecycledSize(result.RecycledBytes) + ".\n\n"
                            + string.Join("\n", details),
                        result.CacheCleanupFailures.Count > 0 && result.Failures.Count == 0
                            ? "Cache cleanup warning"
                            : "Recycle operation warning",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
                else
                {
                    MessageBox.Show(this,
                        result.RecycledMatches.Count + (result.RecycledMatches.Count == 1
                            ? " file was"
                            : " files were") + " sent to the Recycle Bin.\n\n"
                            + "Total size: " + FormatRecycledSize(result.RecycledBytes) + ".",
                        "Recycle complete",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = "Recycle operation failed.";
                Logger.Error("Recycle operation failed.", ex);
                MessageBox.Show(this,
                    "The selected files could not be sent to the Recycle Bin:\n\n" + ex.Message,
                    "Recycle operation error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                ProgressBar.Maximum = 100;
                DeleteButton.IsEnabled = Matches.Count > 0;
                CompareButton.IsEnabled = true;
                SetFolderSelectionEnabled(true);
                CompareImagesCheckBox.IsEnabled = true;
                CompareVideosCheckBox.IsEnabled = true;
            }
        }

        private static string FormatRecycledSize(long bytes)
        {
            double megabytes = bytes / (1024.0 * 1024.0);
            return megabytes >= 1024
                ? (megabytes / 1024).ToString("0.##", CultureInfo.InvariantCulture) + " GB"
                : megabytes.ToString("0.##", CultureInfo.InvariantCulture) + " MB";
        }

        private static RecycleOperationResult RecycleSelectedImages(
            IEnumerable<ImageMatch> selected,
            string currentRoot,
            string currentFolder,
            IProgress<int> progress,
            IProgress<ImageMatch> recycledMatchProgress)
        {
            var recycledMatches = new List<ImageMatch>();
            var failures = new List<string>();
            var cacheCleanupFailures = new List<string>();
            long recycledBytes = 0;
            int completed = 0;

            foreach (ImageMatch match in selected)
            {
                string fullPath = Path.GetFullPath(match.CurrentPath);
                if (!fullPath.StartsWith(currentRoot, StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add(match.CurrentPath + ": file is outside the selected current folder.");
                    Logger.Warn("Recycle rejected for path outside current folder: " + fullPath);
                    progress.Report(++completed);
                    continue;
                }

                try
                {
                    bool stillMatches =
                        FileMatchesIndexedState(
                            match.MasterPath,
                            match.MasterFileLength,
                            match.MasterLastWriteTimeUtcTicks)
                        && FileMatchesIndexedState(
                            fullPath,
                            match.CurrentFileLength,
                            match.CurrentLastWriteTimeUtcTicks);

                    if (!stillMatches)
                    {
                        failures.Add(fullPath + ": file no longer matches its master file.");
                        progress.Report(++completed);
                        continue;
                    }

                    long fileLength = new FileInfo(fullPath).Length;
                    FileSystem.DeleteFile(fullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    recycledMatches.Add(match);
                    recycledBytes += fileLength;
                    recycledMatchProgress.Report(match);
                    Logger.Info("Sent current media file to Recycle Bin: " + fullPath);
                }
                catch (Exception ex)
                {
                    failures.Add(fullPath + ": " + ex.Message);
                    Logger.Error("Could not recycle " + fullPath + ".", ex);
                }

                progress.Report(++completed);
            }

            try
            {
                RemoveIndexCacheEntries(
                    currentFolder,
                    recycledMatches.Select(match => match.CurrentPath));
            }
            catch (Exception ex)
            {
                foreach (ImageMatch match in recycledMatches)
                {
                    cacheCleanupFailures.Add(match.CurrentPath + ": " + ex.Message);
                }

                Logger.Error("Could not remove cache entries for recycled files.", ex);
            }

            return new RecycleOperationResult(recycledMatches, failures, cacheCleanupFailures, recycledBytes);
        }

        private void ClearResults()
        {
            Matches.Clear();
            ResultsCountTextBlock.Text = string.Empty;
            ProgressBar.Value = 0;
            StatusTextBlock.Text = "Choose both folders to begin.";
            DeleteButton.IsEnabled = false;
        }

        private static void ConfigureLogging()
        {
            string logDirectory = Path.Combine(
                Path.GetTempPath(),
                "ImageDups");
            Directory.CreateDirectory(logDirectory);

            var hierarchy = (Hierarchy)LogManager.GetRepository();
            var appender = new RollingFileAppender
            {
                Name = "DailyFileAppender",
                File = Path.Combine(logDirectory, "ImageDups-"),
                AppendToFile = true,
                RollingStyle = RollingFileAppender.RollingMode.Date,
                DatePattern = "yyyyMMdd'.log'",
                StaticLogFileName = false,
                Layout = new PatternLayout("%date{yyyy-MM-dd HH:mm:ss.fff} [%level] %message%newline")
            };
            appender.ActivateOptions();
            hierarchy.Root.AddAppender(appender);
            hierarchy.Root.Level = log4net.Core.Level.Info;
            hierarchy.Configured = true;
        }
    }

    internal sealed class FolderCleanupResult
    {
        public int DeletedCount { get; private set; }
        public List<string> Failures { get; private set; }

        public FolderCleanupResult(int deletedCount, IEnumerable<string> failures)
        {
            DeletedCount = deletedCount;
            Failures = failures.ToList();
        }
    }

    internal sealed class IndexedImage
    {
        public string Path { get; private set; }
        public string ContentHash { get; private set; }
        public ulong PerceptualHash { get; private set; }
        public long FileLength { get; private set; }
        public long LastWriteTimeUtcTicks { get; private set; }

        public IndexedImage(
            string path,
            string contentHash,
            ulong perceptualHash,
            long fileLength,
            long lastWriteTimeUtcTicks)
        {
            Path = path;
            ContentHash = contentHash;
            PerceptualHash = perceptualHash;
            FileLength = fileLength;
            LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
        }
    }

    internal sealed class RecycleOperationResult
    {
        public List<ImageMatch> RecycledMatches { get; private set; }
        public List<string> Failures { get; private set; }
        public List<string> CacheCleanupFailures { get; private set; }
        public long RecycledBytes { get; private set; }

        public RecycleOperationResult(
            IEnumerable<ImageMatch> recycledMatches,
            IEnumerable<string> failures,
            IEnumerable<string> cacheCleanupFailures,
            long recycledBytes)
        {
            RecycledMatches = recycledMatches.ToList();
            Failures = failures.ToList();
            CacheCleanupFailures = cacheCleanupFailures.ToList();
            RecycledBytes = recycledBytes;
        }
    }

    internal sealed class MatchScanResult : List<ImageMatch>
    {
        public int MasterImagesTotal { get; private set; }
        public int CurrentImagesTotal { get; private set; }
        public int CachedMasterImages { get; private set; }
        public int ProcessedMasterImages { get; private set; }
        public int CachedCurrentImages { get; private set; }
        public int ProcessedCurrentImages { get; private set; }
        public int UnsupportedImages { get; private set; }
        public List<string> CacheFilePaths { get; private set; }
        public int CacheFilesRead { get { return CacheFilePaths.Count; } }
        public MatchScanResult(
            IEnumerable<ImageMatch> matches,
            int cachedMasterImages,
            int processedMasterImages,
            int cachedCurrentImages,
            int processedCurrentImages,
            IEnumerable<string> cacheFilePaths,
            int unsupportedImages,
            int masterImagesTotal,
            int currentImagesTotal)
            : base(matches)
        {
            MasterImagesTotal = masterImagesTotal;
            CurrentImagesTotal = currentImagesTotal;
            CachedMasterImages = cachedMasterImages;
            ProcessedMasterImages = processedMasterImages;
            CachedCurrentImages = cachedCurrentImages;
            ProcessedCurrentImages = processedCurrentImages;
            CacheFilePaths = cacheFilePaths.ToList();
            UnsupportedImages = unsupportedImages;
        }
    }

    public sealed class ImageMatch
    {
        public string MasterPath { get; private set; }
        public string CurrentPath { get; private set; }
        public long MasterFileLength { get; private set; }
        public long MasterLastWriteTimeUtcTicks { get; private set; }
        public long CurrentFileLength { get; private set; }
        public long CurrentLastWriteTimeUtcTicks { get; private set; }
        public BitmapSource MasterThumbnail { get; private set; }
        public BitmapSource CurrentThumbnail { get; private set; }
        public string MasterDetails { get; private set; }
        public string CurrentDetails { get; private set; }
        public string ComparisonDetails { get; private set; }
        public bool IsVideo { get; private set; }
        public string MediaTypeLabel
        {
            get { return IsVideo ? "VIDEO" : "IMAGE"; }
        }
        public bool IsExactFileMatch { get; private set; }
        public int ByteSimilarityThreshold { get; private set; }
        public int PerceptualSimilarityThreshold { get; private set; }
        public bool IsSelected { get; set; }

        internal ImageMatch(
            IndexedImage masterImage,
            IndexedImage currentImage,
            bool isExactFileMatch,
            double byteSimilarity,
            int perceptualHashSimilarity,
            int byteSimilarityThreshold,
            int perceptualSimilarityThreshold,
            bool isVideo)
        {
            MasterPath = masterImage.Path;
            CurrentPath = currentImage.Path;
            MasterFileLength = masterImage.FileLength;
            MasterLastWriteTimeUtcTicks = masterImage.LastWriteTimeUtcTicks;
            CurrentFileLength = currentImage.FileLength;
            CurrentLastWriteTimeUtcTicks = currentImage.LastWriteTimeUtcTicks;
            IsVideo = isVideo;
            MasterThumbnail = isVideo ? null : LoadThumbnail(MasterPath);
            CurrentThumbnail = isVideo ? null : LoadThumbnail(CurrentPath);
            MasterDetails = LoadDetails(MasterPath, isVideo);
            CurrentDetails = LoadDetails(CurrentPath, isVideo);
            IsExactFileMatch = isExactFileMatch;
            ByteSimilarityThreshold = byteSimilarityThreshold;
            PerceptualSimilarityThreshold = perceptualSimilarityThreshold;
            ComparisonDetails = isVideo
                ? "SHA-256: exact match\nVideo matches require identical file content."
                : string.Format(
                    "SHA-256 exact-file indicator: {0}% ({1})\nByte-content similarity: {2:0.##}% (threshold: {3}%)\npHash similarity: {4}% (threshold: {5}%; {6})",
                    isExactFileMatch ? 100 : 0,
                    isExactFileMatch ? "identical file" : "different file content",
                    byteSimilarity,
                    byteSimilarityThreshold,
                    perceptualHashSimilarity,
                    perceptualSimilarityThreshold,
                    isExactFileMatch ? "exact-file match" : "pHash match; review before recycle");
            IsSelected = isExactFileMatch;
        }

        private static string LoadDetails(string path, bool isVideo)
        {
            var file = new FileInfo(path);
            if (isVideo)
            {
                return string.Format(
                    "Video file\nSize: {0}\nFormat: {1}\nModified: {2}",
                    FormatFileSize(file.Length),
                    Path.GetExtension(path).TrimStart('.').ToUpperInvariant(),
                    file.LastWriteTime.ToString("g"));
            }

            BitmapDecoder decoder = BitmapDecoder.Create(
                new Uri(path),
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            BitmapFrame frame = decoder.Frames[0];
            string format = decoder.CodecInfo == null
                ? Path.GetExtension(path).TrimStart('.').ToUpperInvariant()
                : decoder.CodecInfo.FriendlyName;

            return string.Format(
                "Dimensions: {0} × {1}\nSize: {2}\nFormat: {3}\nModified: {4}",
                frame.PixelWidth,
                frame.PixelHeight,
                FormatFileSize(file.Length),
                format,
                file.LastWriteTime.ToString("g"));
        }

        private static string FormatFileSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int unitIndex = 0;
            while (size >= 1024 && unitIndex < units.Length - 1)
            {
                size /= 1024;
                unitIndex++;
            }

            return unitIndex == 0
                ? string.Format("{0} {1}", bytes, units[unitIndex])
                : string.Format("{0:0.##} {1}", size, units[unitIndex]);
        }

        private static BitmapImage LoadThumbnail(string path)
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(path);
            image.DecodePixelWidth = 240;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
    }

    internal sealed class ScanProgress
    {
        public int Completed { get; private set; }
        public int Total { get; private set; }
        public string Stage { get; private set; }
        public int CachedMasterImages { get; private set; }
        public int ProcessedMasterImages { get; private set; }
        public int CachedCurrentImages { get; private set; }
        public int ProcessedCurrentImages { get; private set; }
        public List<string> CacheFilePaths { get; private set; }
        public int CacheFilesRead { get { return CacheFilePaths.Count; } }
        public int ProcessingImagesCompleted { get; private set; }
        public int ProcessingImagesTotal { get; private set; }
        public TimeSpan ImageProcessingTime { get; private set; }
        public int ComparisonImagesCompleted { get; private set; }
        public int ComparisonImagesTotal { get; private set; }
        public TimeSpan ComparisonImageProcessingTime { get; private set; }

        public ScanProgress(
            int completed,
            int total,
            string stage,
            int cachedMasterImages,
            int processedMasterImages,
            int cachedCurrentImages,
            int processedCurrentImages,
            IEnumerable<string> cacheFilePaths,
            int processingImagesCompleted,
            int processingImagesTotal,
            TimeSpan imageProcessingTime,
            int comparisonImagesCompleted,
            int comparisonImagesTotal,
            TimeSpan comparisonImageProcessingTime)
        {
            Completed = completed;
            Total = total;
            Stage = stage;
            CachedMasterImages = cachedMasterImages;
            ProcessedMasterImages = processedMasterImages;
            CachedCurrentImages = cachedCurrentImages;
            ProcessedCurrentImages = processedCurrentImages;
            CacheFilePaths = cacheFilePaths.ToList();
            ProcessingImagesCompleted = processingImagesCompleted;
            ProcessingImagesTotal = processingImagesTotal;
            ImageProcessingTime = imageProcessingTime;
            ComparisonImagesCompleted = comparisonImagesCompleted;
            ComparisonImagesTotal = comparisonImagesTotal;
            ComparisonImageProcessingTime = comparisonImageProcessingTime;
        }
    }
}
