using System.Windows;
using LabOps.Core.Infrastructure;
using LabOps.Core.Sync;

namespace LabOps.App.Views;

/// <summary>
/// Lists the files changed in a repository outside the app (a Claude session in a terminal, or
/// labops run by hand) and lets the person choose which to save. Records are chosen to start with;
/// rule files never are, because saving one changes the repository for everyone.
/// </summary>
public partial class SaveChangesWindow : Window
{
    private readonly Func<UnsavedFile, Task<string>> _diff;
    private readonly List<Row> _rows;
    private IReadOnlyList<UnsavedFile>? _chosen;
    // Set once the window has closed, so a change still being read is not shown over nothing.
    private bool _closed;

    private SaveChangesWindow(Window? owner, string repositoryName, UnsavedChanges changes, Func<UnsavedFile, Task<string>> diff)
    {
        InitializeComponent();
        Owner = owner;
        Title = AppInfo.ProductName;
        _diff = diff;

        var count = changes.Records.Count + changes.RuleFiles.Count;
        Message.Text = $"{count} file{(count == 1 ? " was" : "s were")} changed in {repositoryName} outside LabOps (by a Claude session "
            + "in a terminal, or labops run by hand) and not saved. Choose what to save: the check every save passes runs first, "
            + "and a change it refuses is not saved and stays in the files to fix.";

        var records = changes.Records.Select(f => new Row(f, f.Item is null ? f.Path : $"{f.Item}: {Within(f)}", isChosen: true)).ToList();
        var rules = changes.RuleFiles.Select(f => new Row(f, Named(f), isChosen: false)).ToList();
        _rows = [.. records, .. rules];
        Records.ItemsSource = records;
        Rules.ItemsSource = rules;
        RecordsPanel.Visibility = records.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RulesPanel.Visibility = rules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Closed += (_, _) => _closed = true;
        if (records.Count == 0)
        {
            RulesPanel.Margin = new Thickness(0);
        }
    }

    /// <summary>The files chosen to save, or null if cancelled or none was chosen.</summary>
    /// <param name="diff">Shows what changed in one file.</param>
    public static IReadOnlyList<UnsavedFile>? Ask(
        Window? owner, string repositoryName, UnsavedChanges changes, Func<UnsavedFile, Task<string>> diff)
    {
        var window = new SaveChangesWindow(owner, repositoryName, changes, diff);
        return window.ShowDialog() == true ? window._chosen : null;
    }

    /// <summary>A file by its path, and for a rename the path it came from too.</summary>
    private static string Named(UnsavedFile file) =>
        file.OriginalPath is null ? file.Path : $"{file.Path} (from {file.OriginalPath})";

    /// <summary>The file's path below its item's folder, which is what tells two files of one project apart.</summary>
    private static string Within(UnsavedFile file)
    {
        var at = file.Path.LastIndexOf("/" + file.Item + "/", StringComparison.Ordinal);
        return at < 0 ? file.Path : file.Path[(at + file.Item!.Length + 2)..];
    }

    private async void OnShow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not Row row)
        {
            return;
        }

        string text;
        try
        {
            text = await _diff(row.File).ConfigureAwait(true);
        }
        // An async void handler's exception would reach the dispatcher and close the app; showing
        // the change is only a look, so whatever stops it (git missing, a timeout) is just said.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            text = "The change could not be shown: " + ex.Message;
        }

        // Cancelled or saved while the change was being read: a closed window cannot own another.
        if (_closed)
        {
            return;
        }

        TextWindow.Show(this, $"{row.File.Path} ({row.File.Change})", text);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var chosen = _rows.Where(r => r.IsChosen).Select(r => r.File).ToList();
        if (chosen.Count == 0)
        {
            MessageBox.Show(this, "Choose at least one file to save, or Cancel.", AppInfo.ProductName);
            return;
        }

        var rules = chosen.Where(f => !f.IsRecord).ToList();
        if (rules.Count > 0 && MessageBox.Show(this,
                $"Save {(rules.Count == 1 ? "this rule file" : $"these {rules.Count} rule files")} for everyone?\n\n- "
                + string.Join("\n- ", rules.Select(Named))
                + "\n\nThey change how the repository works for everyone who uses it.",
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        _chosen = chosen;
        DialogResult = true;
    }

    /// <summary>One file in the list; WPF writes the box's state back to <see cref="IsChosen"/>.</summary>
    private sealed class Row(UnsavedFile file, string label, bool isChosen)
    {
        public UnsavedFile File { get; } = file;

        public string Label { get; } = label;

        public bool IsChosen { get; set; } = isChosen;

        // What screen readers and UI Automation read for the list item.
        public override string ToString() => $"{Label} ({File.Change})";
    }
}
