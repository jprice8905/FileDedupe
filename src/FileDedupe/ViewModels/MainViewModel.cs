using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FileDedupe.Core;
using FileDedupe.Core.Archiving;
using FileDedupe.Core.Duplicates;
using FileDedupe.Core.Models;
using FileDedupe.Core.Reporting;
using FileDedupe.Core.Scanning;
using FileDedupe.Services;

namespace FileDedupe.ViewModels;

/// <summary>
/// Coordinates the workflow. It owns no file-system or database code - everything goes
/// through <see cref="IDedupeService"/> - and raises dialogs only through
/// <see cref="IFileDialogService"/>, so nothing here depends on WinUI directly.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly IDedupeService _dedupeService;
    private readonly IFileDialogService _dialogService;

    private ArchivePlan? _currentPlan;

    public MainViewModel(IDedupeService dedupeService, IFileDialogService dialogService)
    {
        _dedupeService = dedupeService;
        _dialogService = dialogService;

        MinimumFileSizeText = PreviewReportWriter.FormatSize(_dedupeService.Settings.MinimumFileSizeBytes);
        ArchiveModeText = _dedupeService.Settings.ArchiveMode.ToString();
    }

    /// <summary>Scan order. Index 0 is the primary root and is treated as authoritative.</summary>
    public ObservableCollection<ScanDirectory> Directories { get; } = [];

    [ObservableProperty]
    public partial string? ArchiveDirectory { get; set; }

    [ObservableProperty]
    public partial bool PreviewMode { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = "Add one or more directories to begin.";

    [ObservableProperty]
    public partial string ResultsSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int DuplicateCount { get; set; }

    [ObservableProperty]
    public partial string DuplicateSizeText { get; set; } = "0 B";

    [ObservableProperty]
    public partial int TotalFilesScanned { get; set; }

    [ObservableProperty]
    public partial int PotentialDuplicateCount { get; set; }

    [ObservableProperty]
    public partial bool IsProgressIndeterminate { get; set; }

    [ObservableProperty]
    public partial double ProgressValue { get; set; }

    [ObservableProperty]
    public partial double ProgressMaximum { get; set; } = 1;

    public string MinimumFileSizeText { get; }

    public string ArchiveModeText { get; }

    [RelayCommand]
    private async Task AddDirectoryAsync()
    {
        var folder = await _dialogService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        if (Directories.Any(d => string.Equals(d.Path, folder, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"'{folder}' is already in the list.";
            return;
        }

        Directories.Add(new ScanDirectory(Directories.Count, folder));
        StatusMessage = Directories.Count == 1
            ? $"Primary directory set to '{folder}'."
            : $"Added '{folder}' as directory {Directories.Count}.";
    }

    [RelayCommand]
    private void RemoveDirectory(ScanDirectory? directory)
    {
        if (directory is null)
        {
            return;
        }

        Directories.Remove(directory);

        // Ordinals must stay contiguous: position 0 is what makes a root primary.
        for (var i = 0; i < Directories.Count; i++)
        {
            Directories[i] = new ScanDirectory(i, Directories[i].Path);
        }

        StatusMessage = "Directory removed.";
    }

    [RelayCommand]
    private async Task AddArchiveDirectoryAsync()
    {
        var folder = await _dialogService.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        ArchiveDirectory = folder;
        StatusMessage = $"Archive root set to '{folder}'.";
    }

    /// <summary>
    /// Runs the whole workflow in one go: count, scan, find duplicates, then archive
    /// (or log a preview). The progress bar is repurposed for each phase in turn, and
    /// <see cref="StatusMessage"/> names whichever phase is currently running.
    /// </summary>
    [RelayCommand]
    private async Task ScanAsync()
    {
        if (Directories.Count == 0)
        {
            await _dialogService.ShowMessageAsync("Nothing to scan", "Add at least one directory first.");
            return;
        }

        if (string.IsNullOrWhiteSpace(ArchiveDirectory))
        {
            await _dialogService.ShowMessageAsync("Archive directory required", "Choose an archive directory first.");
            return;
        }

        await RunAsync(async () =>
        {
            _currentPlan = null;
            TotalFilesScanned = 0;
            PotentialDuplicateCount = 0;
            DuplicateCount = 0;
            DuplicateSizeText = "0 B";
            ResultsSummary = string.Empty;

            var roots = Directories.Select(d => d.Path).ToArray();

            // Phase 1: count files so the scan phase below can show determinate progress.
            IsProgressIndeterminate = true;
            StatusMessage = "Counting files...";
            var totalFiles = await _dedupeService.CountFilesAsync(
                roots,
                new Progress<FileCountProgress>(p => StatusMessage = $"Counting files... {p.Count:N0} found"));

            // Phase 2: catalogue every qualifying file.
            IsProgressIndeterminate = false;
            ProgressMaximum = Math.Max(totalFiles, 1);
            ProgressValue = 0;

            var summary = await _dedupeService.ScanAsync(
                roots,
                new Progress<ScanProgress>(p =>
                {
                    ProgressValue = Math.Min(p.FilesRecorded, ProgressMaximum);
                    StatusMessage =
                        $"Scanning... {p.FilesRecorded:N0} of {totalFiles:N0} files, {p.Skipped:N0} skipped. {p.CurrentDirectory}";
                }));

            TotalFilesScanned = summary.FilesRecorded;
            ProgressValue = ProgressMaximum;

            if (summary.FilesRecorded == 0)
            {
                ResultsSummary = "No files were catalogued, so there is nothing to dedupe.";
                StatusMessage = "Done";
                return;
            }

            // Phase 3: group by size, then hash the candidates to confirm true duplicates.
            ProgressValue = 0;
            ProgressMaximum = 1;
            StatusMessage = "Deduping...";

            var plan = await _dedupeService.BuildArchivePlanAsync(
                ArchiveDirectory!,
                new Progress<DuplicateProgress>(p =>
                {
                    if (p.TotalToHash > 0)
                    {
                        PotentialDuplicateCount = p.TotalToHash;
                        ProgressMaximum = p.TotalToHash;
                    }

                    ProgressValue = p.FilesHashed;
                    StatusMessage = $"Deduping... {p.FilesHashed:N0} of {p.TotalToHash:N0} candidates hashed.";
                }));

            _currentPlan = plan;
            DuplicateCount = plan.FileCount;
            DuplicateSizeText = PreviewReportWriter.FormatSize(plan.TotalBytes);

            if (plan.FileCount == 0)
            {
                ResultsSummary = "No duplicates were found.";
                StatusMessage = "Done";
                return;
            }

            // Phase 4: either log the plan (preview) or carry it out for real.
            if (PreviewMode)
            {
                IsProgressIndeterminate = true;
                StatusMessage = "Logging...";

                var written = await WritePreviewAsync(plan);

                IsProgressIndeterminate = false;
                if (written)
                {
                    ProgressValue = ProgressMaximum;
                    StatusMessage = "Done";
                }

                return;
            }

            ProgressValue = 0;
            ProgressMaximum = plan.FileCount;
            StatusMessage = "Archiving...";

            var result = await _dedupeService.ExecuteArchivePlanAsync(
                plan,
                new Progress<ArchiveProgress>(p =>
                {
                    ProgressValue = p.Completed;
                    StatusMessage = $"Archiving {p.Completed:N0} of {p.Total:N0}... {p.CurrentFile}";
                }));

            ProgressValue = ProgressMaximum;
            ResultsSummary =
                $"Archived {result.Archived:N0} duplicate(s) totalling {PreviewReportWriter.FormatSize(result.BytesArchived)}" +
                (result.Failed > 0 ? $"; {result.Failed:N0} failed (see the error log)." : ".");
            StatusMessage = "Done";
        });
    }

    [RelayCommand]
    private async Task UpdateFileRecordsAsync()
    {
        await RunAsync(async () =>
        {
            var removed = await _dedupeService.PurgeArchivedRecordsAsync();
            StatusMessage = $"Removed {removed:N0} archived record(s) from the database.";
            ResultsSummary = StatusMessage;
        });
    }

    /// <summary>Returns false (and leaves <see cref="StatusMessage"/> explaining why) if the user cancelled.</summary>
    private async Task<bool> WritePreviewAsync(ArchivePlan plan)
    {
        var destination = await _dialogService.PickSaveFileAsync(
            $"filededupe-preview-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        if (string.IsNullOrWhiteSpace(destination))
        {
            StatusMessage = $"Preview cancelled. {plan.FileCount:N0} duplicate(s) found, nothing was written.";
            return false;
        }

        await _dedupeService.WritePreviewReportAsync(plan, ArchiveDirectory!, destination);

        ResultsSummary =
            $"Preview only - no files were moved. {plan.FileCount:N0} duplicate(s) in " +
            $"{plan.DuplicateGroupCount:N0} set(s), totalling {PreviewReportWriter.FormatSize(plan.TotalBytes)}. " +
            $"Written to '{destination}'.";
        return true;
    }

    /// <summary>
    /// Runs an operation with the busy flag set and converts any unhandled failure into
    /// a dialog, so a background exception cannot leave the UI stuck in a busy state.
    /// </summary>
    private async Task RunAsync(Func<Task> operation)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Operation failed: {ex.Message}";
            await _dialogService.ShowMessageAsync("Operation failed", ex.ToString());
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>A selected directory and its position in the scan order.</summary>
public sealed record ScanDirectory(int Ordinal, string Path)
{
    public string Display => Ordinal == 0 ? $"1. {Path}  (primary)" : $"{Ordinal + 1}. {Path}";
}
