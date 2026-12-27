using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using SmartDiskHub.Desktop.Converters;

namespace SmartDiskHub.Desktop.Controls;

public sealed record DeletePreviewItem(
    string DisplayName,
    string FullPath,
    long Size,
    bool IsFolder = false,
    string? Category = null,
    bool RecycleBinAvailable = true,
    string? RecycleBinReason = null,
    bool InitialSelected = true);

public sealed record DeletePreviewRequest(
    string Title,
    string Subtitle,
    IReadOnlyList<DeletePreviewItem> Items,
    bool AllowItemSelection = true,
    bool RequiresPermanentConfirmation = false,
    string? RecycleBinWarning = null,
    int MaxDisplayedItems = 0,
    string ConfirmLabel = "Move to Recycle Bin",
    string PermanentConfirmLabel = "Delete permanently",
    string CancelLabel = "Cancel");

public sealed record DeletePreviewResult(
    bool Confirmed,
    bool PermanentConfirmed,
    IReadOnlyList<string> SelectedPaths)
{
    public static DeletePreviewResult Cancelled { get; } = new(false, false, []);
}

public sealed class DeletePreviewRow : INotifyPropertyChanged
{
    private bool _isSelected;
    private readonly Action _onSelectionChanged;

    public DeletePreviewItem Item { get; }
    public bool ShowCheckbox { get; }
    public string DisplayName => Item.IsFolder ? $"[Folder] {Item.DisplayName}" : Item.DisplayName;
    public string FullPath => Item.FullPath;
    public long Size => Item.Size;
    public string SizeText => Item.IsFolder ? "Folder" : SizeFormatter.Format(Item.Size);
    public string BinLabel => Item.RecycleBinAvailable ? "Recycle Bin" : "Permanent";
    public string BinTone => Item.RecycleBinAvailable ? "ok" : "bad";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            _onSelectionChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DeletePreviewRow(DeletePreviewItem item, bool showCheckbox, Action onSelectionChanged)
    {
        Item = item;
        ShowCheckbox = showCheckbox;
        _isSelected = item.InitialSelected;
        _onSelectionChanged = onSelectionChanged;
    }
}

public partial class DeletePreviewDialog : Window
{
    private readonly DeletePreviewRequest _request;
    private readonly List<DeletePreviewRow> _allRows;
    private readonly ObservableCollection<DeletePreviewRow> _visibleRows = [];

    public DeletePreviewResult Result { get; private set; } = DeletePreviewResult.Cancelled;

    public DeletePreviewDialog(DeletePreviewRequest request)
    {
        InitializeComponent();
        _request = request;

        Title = request.Title;
        TitleText.Text = request.Title;
        SubtitleText.Text = request.Subtitle;
        CancelBtn.Content = request.CancelLabel;

        _allRows = request.Items
            .Select(i => new DeletePreviewRow(i, request.AllowItemSelection, UpdateSummary))
            .ToList();

        var limit = request.MaxDisplayedItems > 0
            ? Math.Min(request.MaxDisplayedItems, _allRows.Count)
            : _allRows.Count;

        // Never silently select and delete hidden items past MaxDisplayedItems.
        for (int i = limit; i < _allRows.Count; i++)
            _allRows[i].IsSelected = false;

        foreach (var row in _allRows.Take(limit))
            _visibleRows.Add(row);

        ItemsList.ItemsSource = _visibleRows;
        BulkSelectPanel.Visibility = request.AllowItemSelection ? Visibility.Visible : Visibility.Collapsed;

        var remaining = _allRows.Count - limit;
        if (remaining > 0)
        {
            MoreItemsFooter.Visibility = Visibility.Visible;
            MoreItemsText.Text = $"and {remaining:N0} more";
            DisplayedCountText.Text = $"Showing {limit:N0} of {_allRows.Count:N0}";
        }
        else
        {
            DisplayedCountText.Text = $"{_allRows.Count:N0} item{(_allRows.Count == 1 ? "" : "s")}";
        }

        ApplyBannerAndConfirmState();
        UpdateSummary();
    }

    public static DeletePreviewResult ShowModal(Window? owner, DeletePreviewRequest request)
    {
        var dlg = new DeletePreviewDialog(request);
        if (owner is not null && owner.IsLoaded)
            dlg.Owner = owner;
        dlg.ShowDialog();
        return dlg.Result;
    }

    private void ApplyBannerAndConfirmState()
    {
        var anyNoBin = _request.RequiresPermanentConfirmation || _allRows.Any(r => !r.Item.RecycleBinAvailable);
        var dangerBg = TryFindResource("DangerSoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 220, 38, 38));
        var dangerBd = TryFindResource("DangerBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(220, 38, 38));
        var okBg = TryFindResource("AccentSoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(30, 34, 197, 94));
        var okBd = TryFindResource("AccentBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(34, 197, 94));

        if (anyNoBin)
        {
            RecycleBinBanner.Background = dangerBg;
            RecycleBinBanner.BorderBrush = dangerBd;
            RecycleBinStatusTitle.Text = "Recycle Bin unavailable — permanent deletion warning";
            RecycleBinStatusDetail.Text = string.IsNullOrWhiteSpace(_request.RecycleBinWarning)
                ? "One or more items are on a destination without a Recycle Bin. Confirmed items cannot be recovered."
                : _request.RecycleBinWarning;

            PermanentConfirmPanel.Background = dangerBg;
            PermanentConfirmPanel.BorderBrush = dangerBd;
            PermanentConfirmPanel.Visibility = Visibility.Visible;
            ConfirmBtn.Content = _request.PermanentConfirmLabel;
            ConfirmBtn.Style = TryFindResource("DangerButton") as Style ?? ConfirmBtn.Style;
        }
        else
        {
            RecycleBinBanner.Background = okBg;
            RecycleBinBanner.BorderBrush = okBd;
            RecycleBinStatusTitle.Text = "Recycle Bin available (recoverable)";
            RecycleBinStatusDetail.Text = "Selected items will be moved to the Windows Recycle Bin so you can restore them.";
            PermanentConfirmPanel.Visibility = Visibility.Collapsed;
            ConfirmBtn.Content = _request.ConfirmLabel;
        }
    }

    private bool RequiresPermanentCheckForSelection() =>
        _request.RequiresPermanentConfirmation ||
        _allRows.Any(r => r.IsSelected && !r.Item.RecycleBinAvailable);

    private void UpdateSummary()
    {
        var selected = _allRows.Where(r => r.IsSelected).ToList();
        var totalBytes = selected.Sum(r => r.Size);
        var folders = selected.Count(r => r.Item.IsFolder);
        var files = selected.Count - folders;

        TotalsText.Text = folders > 0
            ? $"Selected: {files:N0} file{(files == 1 ? "" : "s")}, {folders:N0} folder{(folders == 1 ? "" : "s")} · {SizeFormatter.Format(totalBytes)}"
            : $"Selected: {selected.Count:N0} file{(selected.Count == 1 ? "" : "s")} · {SizeFormatter.Format(totalBytes)}";

        var categories = selected
            .Select(r => r.Item.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        CategorySummaryText.Text = categories.Length > 0 ? string.Join(" · ", categories) : string.Empty;

        var needsPermCheck = RequiresPermanentCheckForSelection();
        var dangerBg = TryFindResource("DangerSoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(40, 220, 38, 38));
        var dangerBd = TryFindResource("DangerBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(220, 38, 38));
        var okBg = TryFindResource("AccentSoftBrush") as Brush ?? new SolidColorBrush(Color.FromArgb(30, 34, 197, 94));
        var okBd = TryFindResource("AccentBorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(34, 197, 94));

        if (needsPermCheck)
        {
            RecycleBinBanner.Background = dangerBg;
            RecycleBinBanner.BorderBrush = dangerBd;
            RecycleBinStatusTitle.Text = "Recycle Bin unavailable — permanent deletion warning";
            RecycleBinStatusDetail.Text = string.IsNullOrWhiteSpace(_request.RecycleBinWarning)
                ? "One or more selected items are on a destination without a Recycle Bin. Confirmed items cannot be recovered."
                : _request.RecycleBinWarning;
            if (TryFindResource("DangerButton") as Style is { } dangerStyle)
                ConfirmBtn.Style = dangerStyle;
        }
        else
        {
            RecycleBinBanner.Background = okBg;
            RecycleBinBanner.BorderBrush = okBd;
            RecycleBinStatusTitle.Text = "Recycle Bin available (recoverable)";
            RecycleBinStatusDetail.Text = "Selected items will be moved to the Windows Recycle Bin so you can restore them.";
            if (TryFindResource("PrimaryButton") as Style is { } primaryStyle)
                ConfirmBtn.Style = primaryStyle;
        }

        PermanentConfirmPanel.Visibility = needsPermCheck ? Visibility.Visible : Visibility.Collapsed;
        ConfirmBtn.Content = needsPermCheck ? _request.PermanentConfirmLabel : _request.ConfirmLabel;
        ConfirmBtn.IsEnabled = selected.Count > 0 && (!needsPermCheck || PermanentConfirmCheck.IsChecked == true);
    }

    private void PermanentConfirmCheck_Changed(object sender, RoutedEventArgs e) => UpdateSummary();

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _allRows) row.IsSelected = true;
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _allRows) row.IsSelected = false;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Result = DeletePreviewResult.Cancelled;
        DialogResult = false;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        var selectedPaths = _allRows.Where(r => r.IsSelected).Select(r => r.FullPath).ToList();
        var needsPerm = RequiresPermanentCheckForSelection();
        if (selectedPaths.Count == 0 || (needsPerm && PermanentConfirmCheck.IsChecked != true))
            return;

        Result = new DeletePreviewResult(true, needsPerm && PermanentConfirmCheck.IsChecked == true, selectedPaths);
        DialogResult = true;
    }
}
