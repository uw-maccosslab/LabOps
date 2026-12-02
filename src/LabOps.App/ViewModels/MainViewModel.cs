using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LabOps.App.Services;
using LabOps.App.Views;
using LabOps.Core.Engines;
using LabOps.Core.GitHub;
using LabOps.Core.Infrastructure;
using LabOps.Core.Processes;
using LabOps.Core.Quotes;
using LabOps.Core.Repositories;
using LabOps.Core.Setup;
using LabOps.Core.Sync;

namespace LabOps.App.ViewModels;

/// <summary>The parts of the app, one per repository.</summary>
public enum AppArea
{
    Projects,
    Quotes,
    Protocols,
}

/// <summary>
/// The main window: which area is showing, the Quotes area (the quote list, the selected quote
/// and its actions), and the status bar for every repository. The Projects and Protocols areas
/// have their own view models, <see cref="ProjectsViewModel"/> and <see cref="ProtocolsViewModel"/>.
/// </summary>
/// <remarks>
/// Every action that changes a quote ends with a save and sync, so the user never has to think
/// about git: what they see is what everyone else sees a moment later.
/// </remarks>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private readonly Workspace _workspace;
    private readonly QuoteEngine _engine;
    private readonly GitHubCli _gh;
    private readonly SetupService _setup;
    private readonly QuoteSearch _search;
    private readonly UpdateService _updates;
    private readonly WorkTracker _work;
    private readonly ILogger<MainViewModel> _log;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<RepositoryKind, SyncStatus> _syncStatus = [];
    private readonly Dictionary<RepositoryKind, CheckRun?> _checks = [];
    private DispatcherTimer? _timer;

    // A lab repository needs a newer app than this one: which (as the banner names them) and the
    // version needed (ShowTooOld).
    private bool _needsUpdate;
    private string? _tooOldFor;
    private Version? _needs;
    private List<QuoteSummary> _all = [];

    public MainViewModel(
        Workspace workspace, QuoteEngine engine, GitHubCli gh, SetupService setup, QuoteSearch search,
        UpdateService updates, WorkTracker work, ChatViewModel chat, ProjectsViewModel projects, ProtocolsViewModel protocols,
        ILogger<MainViewModel> log)
    {
        _workspace = workspace;
        _engine = engine;
        _gh = gh;
        _setup = setup;
        _search = search;
        _updates = updates;
        _work = work;
        _log = log;
        Chat = chat;
        Projects = projects;
        Protocols = protocols;
        _dispatcher = Dispatcher.CurrentDispatcher;
        Projects.ProtocolRequested += (id, version) => _dispatcher.InvokeAsync(async () =>
        {
            Area = AppArea.Protocols;
            await Protocols.ShowAsync(id, version).ConfigureAwait(true);
        });
        Projects.MethodProtocolRequested += draft => _dispatcher.InvokeAsync(async () =>
        {
            Area = AppArea.Protocols;
            await Protocols.WriteFromMethodAsync(draft).ConfigureAwait(true);
        });
        Protocols.VersionPublished += (id, version) => _dispatcher.InvokeAsync(async () =>
        {
            await Projects.RecordPublishedMethodAsync(id, version).ConfigureAwait(true);
            await Protocols.RefreshUsesAsync().ConfigureAwait(true);
        });
        Protocols.ProjectRequested += item =>
        {
            Area = AppArea.Projects;
            Projects.ShowItem(item);
        };

        // The chat says so when the person looks at something other than what it is about.
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Area) or nameof(Selected))
            {
                CheckConversation();
            }

            // A step may have recorded a protocol since the area was last open.
            if (e.PropertyName is nameof(Area) && Area == AppArea.Protocols)
            {
                _ = Protocols.RefreshUsesAsync();
            }
        };
        Projects.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectsViewModel.Selected))
            {
                CheckConversation();
            }
        };
        Protocols.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProtocolsViewModel.Selected))
            {
                CheckConversation();
            }
        };
        Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChatViewModel.IsOpen) or nameof(ChatViewModel.Item) or nameof(ChatViewModel.Repository))
            {
                CheckConversation();
            }
        };

        Query = "";
        Filter = QuoteFilter.Current;
        Area = AppArea.Projects;
        PreviewHtml = MarkdownRenderer.ToHtml(null, "Select a quote to see it here.");
        SyncText = "Starting...";

        Chat.TurnCompleted += OnClaudeTurnCompletedAsync;
        _workspace.RepositoryOpened += OnRepositoryOpened;
        _updates.StatusChanged += s => _dispatcher.InvokeAsync(() => ShowUpdate(s));
        _work.PropertyChanged += OnWorkChanged;
    }

    public ChatViewModel Chat { get; }

    public ProjectsViewModel Projects { get; }

    public ProtocolsViewModel Protocols { get; }

    public ObservableCollection<QuoteSummary> Quotes { get; } = [];

    public IReadOnlyList<QuoteFilter> Filters { get; } = Enum.GetValues<QuoteFilter>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProjectsArea), nameof(IsQuotesArea), nameof(IsProtocolsArea))]
    public partial AppArea Area { get; set; }

    public bool IsProjectsArea => Area == AppArea.Projects;

    public bool IsQuotesArea => Area == AppArea.Quotes;

    public bool IsProtocolsArea => Area == AppArea.Protocols;

    /// <summary>The Quotes area exists only for people with a copy of the quotes.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ShowQuotesCommand))]
    public partial bool HasQuotes { get; set; }

    [ObservableProperty] public partial string Query { get; set; }

    [ObservableProperty] public partial QuoteFilter Filter { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedHeadline), nameof(SelectedDetail), nameof(SelectedIssues),
        nameof(CanSendSelected), nameof(IsSentSelected), nameof(IsAcceptedSelected))]
    [NotifyCanExecuteChangedFor(nameof(AskClaudeCommand), nameof(SendCommand), nameof(MarkAcceptedCommand),
        nameof(MarkInvoicedCommand), nameof(MarkDeclinedCommand), nameof(ReviseCommand), nameof(DraftPdfCommand),
        nameof(OpenFolderCommand), nameof(OpenPdfCommand), nameof(OpenSpreadsheetCommand), nameof(OpenOnGitHubCommand),
        nameof(StatementOfWorkCommand))]
    public partial QuoteSummary? Selected { get; set; }

    [ObservableProperty] public partial bool ShowCalculation { get; set; }

    [ObservableProperty] public partial string PreviewHtml { get; set; }

    [ObservableProperty] public partial string SyncText { get; set; }

    [ObservableProperty] public partial bool SyncProblem { get; set; }

    /// <summary>
    /// The status bar's link to save what was changed in the projects outside the app (a Claude
    /// session in a terminal, labops run by hand); null while nothing is unsaved.
    /// </summary>
    [ObservableProperty] public partial string? UnsavedText { get; set; }

    [ObservableProperty] public partial string? CheckText { get; set; }

    [ObservableProperty] public partial bool CheckFailed { get; set; }

    [ObservableProperty] public partial string? CheckUrl { get; set; }

    [ObservableProperty] public partial string? UpdateText { get; set; }

    [ObservableProperty] public partial bool UpdateReady { get; set; }

    /// <summary>A message for the whole window (setup is not finished, the quotes could not be loaded).</summary>
    [ObservableProperty] public partial string? Banner { get; set; }

    /// <summary>
    /// While a repository needs a newer app: that changes wait, and how the update is going. Apart
    /// from <see cref="Banner"/>, so neither replaces the other's message.
    /// </summary>
    [ObservableProperty] public partial string? UpdateBanner { get; set; }

    /// <summary>The update banner's button; null for none.</summary>
    [ObservableProperty] public partial string? BannerAction { get; set; }

    [ObservableProperty] public partial string? UserText { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NewQuoteCommand), nameof(AskClaudeCommand), nameof(SendCommand),
        nameof(MarkAcceptedCommand), nameof(MarkInvoicedCommand), nameof(MarkDeclinedCommand), nameof(ReviseCommand),
        nameof(DraftPdfCommand), nameof(SyncNowCommand), nameof(StatementOfWorkCommand), nameof(SaveUnsavedCommand))]
    public partial bool IsWorking { get; set; }

    [ObservableProperty] public partial string? WorkingText { get; set; }

    [ObservableProperty] public partial string? Notice { get; set; }

    public bool HasSelection => Selected is not null;

    public bool CanSendSelected => _workspace.CanSend && Selected is { IsDraft: true };

    public bool IsSentSelected => Selected?.Status == "sent";

    public bool IsAcceptedSelected => Selected?.Status == "accepted";

    public string SelectedHeadline => Selected is null ? "" : $"{Selected.QuoteNumber}  ({Selected.Status})";

    public string SelectedDetail
    {
        get
        {
            if (Selected is null)
            {
                return "";
            }

            var q = Selected;
            var lines = new List<string>
            {
                $"{q.Project}",
                $"{q.Client}{(string.IsNullOrWhiteSpace(q.Institution) ? "" : $", {q.Institution}")}",
                $"{q.Total.ToString("C2", Us)} total, {q.PerSample.ToString("C2", Us)} per sample, {q.StudySamples:0.##} study samples",
            };
            var dates = new[] { ("Issued", q.Issued), ("Valid until", q.ValidUntil), ("Sent", q.Sent), ("Accepted", q.Accepted),
                                ("Invoiced", q.Invoiced), ("Declined", q.Declined), ("PO", q.Po),
                                ("Last changed", q.Modified?.ToLocalTime().ToString("yyyy-MM-dd", Us)) }
                .Where(d => !string.IsNullOrWhiteSpace(d.Item2)).Select(d => $"{d.Item1} {d.Item2}");
            lines.Add(string.Join("   ", dates));
            return string.Join("\n", lines.Where(l => !string.IsNullOrWhiteSpace(l)));
        }
    }

    public IReadOnlyList<string> SelectedIssues =>
        Selected is null ? [] : [.. Selected.Issues.Select(i => $"{i.Level}: {i.Message}"), .. Selected.Error is null ? [] : new[] { Selected.Error }];

    private Repository? QuotesRepository => _workspace.Quotes;

    private string? QuotesPath => _workspace.Quotes?.Path;

    private IEnumerable<Repository> OpenRepositories() => _workspace.OpenRepositories();

    // -- startup -----------------------------------------------------------------------------

    /// <summary>Runs setup if needed, then loads and syncs. Called once the window is shown.</summary>
    public async Task InitializeAsync(Window owner)
    {
        LegacyApp.OfferRemoval(owner, App.Services.GetRequiredService<AppSettings>(), App.Services.GetRequiredService<SettingsStore>());
        foreach (var profile in RepositoryProfile.All)
        {
            if (SetupService.FindExistingClone(profile, _workspace.ConfiguredPath(profile)) is { } path)
            {
                _workspace.Open(profile, path);
            }
        }

        var items = await _setup.CheckAsync(_workspace.Projects?.Path, _workspace.Quotes?.Path, _workspace.Protocols?.Path)
            .ConfigureAwait(true);
        if (!SetupService.AllDone(items))
        {
            SetupWindow.Show(owner, App.Services);
        }

        if (!OpenRepositories().Any())
        {
            Banner = "Setup is not finished. Open Setup to download the lab projects.";
            SyncText = "Not set up";
            return;
        }

        await StartWorkingAsync().ConfigureAwait(true);
    }

    private void OnRepositoryOpened(Repository repository)
    {
        var kind = repository.Profile.Kind;
        repository.Sync.StatusChanged += s => _dispatcher.InvokeAsync(() => ShowSync(kind, s));
        repository.Sync.RepositoryUpdated += () => _dispatcher.InvokeAsync(() => ReloadAsync(kind));

        HasQuotes = _workspace.Quotes is not null;
        if (_workspace.Projects is null && HasQuotes)
        {
            Area = AppArea.Quotes;
        }
    }

    private async Task StartWorkingAsync()
    {
        // There are repositories now, so setup's banner, if it showed, is out of date.
        Banner = null;
        foreach (var repository in OpenRepositories())
        {
            repository.ReloadConfig();
            // Before the first sync, so it fetches from the repository's current name.
            if (await repository.UpdateRenamedRemoteAsync().ConfigureAwait(true) is { } renamed)
            {
                _log.LogInformation("The {Repository} clone's origin now points at {Url}.", repository.Profile.Id, renamed);
            }
        }

        _workspace.User = await _gh.GetUserAsync().ConfigureAwait(true);
        UserText = _workspace.User is null ? "Not signed in to GitHub" : $"Signed in as {_workspace.User.Login}";
        ShowTooOld();

        await _work.RunAsync("Getting the latest changes...", async () =>
        {
            foreach (var repository in OpenRepositories())
            {
                await repository.Sync.SyncAsync().ConfigureAwait(true);
            }
        }).ConfigureAwait(true);

        await Projects.ReloadAsync().ConfigureAwait(true);
        await Protocols.ReloadAsync().ConfigureAwait(true);
        await ReloadQuotesAsync().ConfigureAwait(true);
        if (Area == AppArea.Quotes && !HasQuotes)
        {
            Area = AppArea.Projects;
        }

        _timer ??= CreateTimer();
        _ = RefreshChecksAsync();
        // At startup, unless a repository needing a newer app has already had it looked for.
        CheckForUpdatesIfDue();
    }

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(Math.Max(1, _workspace.Settings.FetchIntervalMinutes)) };
        timer.Tick += async (_, _) =>
        {
            CheckForUpdatesIfDue();
            await BackgroundSyncAsync().ConfigureAwait(true);
        };
        timer.Start();
        return timer;
    }

    /// <summary>
    /// Every few hours, look for a new release. Riding on the sync timer costs one comparison per
    /// tick; the download runs in the background, and installing still waits for the user.
    /// Checked even while the user is busy, because nothing it does interrupts them.
    /// </summary>
    private void CheckForUpdatesIfDue()
    {
        var interval = _needsUpdate ? UpdateService.NeededCheckInterval : UpdateService.CheckInterval;
        if (UpdateService.IsCheckDue(_updates.Status, _updates.LastChecked, DateTimeOffset.Now, interval))
        {
            _ = _updates.CheckAsync();
        }
    }

    /// <summary>Brings in others' work quietly, unless the user is in the middle of something.</summary>
    private async Task BackgroundSyncAsync()
    {
        foreach (var repository in OpenRepositories().ToList())
        {
            if (IsWorking || Chat.IsBusy)
            {
                return;
            }

            var status = await repository.Sync.RefreshAsync(fetch: true).ConfigureAwait(true);
            if (status.Behind > 0 && status.Changes.Count == 0)
            {
                await repository.Sync.SyncAsync().ConfigureAwait(true);
            }
        }

        await RefreshChecksAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// Whether a repository needs a newer app than this one. If so, changes wait for the update, its
    /// banner says how the update is going, and the update is looked for now rather than at the next
    /// 4-hourly check.
    /// </summary>
    private void ShowTooOld()
    {
        var old = OpenRepositories().Where(r => r.AppTooOld).ToList();
        _needsUpdate = old.Count > 0;
        _tooOldFor = _needsUpdate ? string.Join(" and ", old.Select(r => r.Profile.DisplayName)) : null;
        _needs = _needsUpdate ? old.Max(r => r.Config.MinAppVersion) : null;
        ShowUpdateBanner();
        OnPropertyChanged(nameof(CanSendSelected));
        Projects.RefreshCommands();
        Protocols.RefreshCommands();
        if (_needsUpdate)
        {
            CheckForUpdatesIfDue();
        }
    }

    /// <summary>The update banner's text and button, for how the update is going now.</summary>
    private void ShowUpdateBanner()
    {
        UpdateBanner = _tooOldFor is not null && _needs is not null ? TooOldText(_tooOldFor, _needs, _updates.Status) : null;
        BannerAction = UpdateBanner is null ? null : TooOldAction(_updates.Status);
    }

    /// <summary>
    /// The banner while a repository needs a newer app (<paramref name="what"/>, needing
    /// <paramref name="needs"/>): that changes wait for the update, and how the update is going.
    /// </summary>
    internal static string TooOldText(string what, Version needs, UpdateStatus update)
    {
        var start = $"This version of {AppInfo.ProductName} is too old for the {what} (it needs {needs}), so changes wait for the update.";
        return update.Stage switch
        {
            UpdateStage.Checking => $"{start} Looking for it...",
            UpdateStage.Downloading => $"{start} Downloading {update.AvailableVersion} ({update.DownloadPercent}%)...",
            UpdateStage.ReadyToApply when update.Error is not null => $"{start} {update.AvailableVersion} did not install last time; see why.",
            // Downloaded before the repository asked for more: no check runs while an update waits,
            // so the one needed comes only after this restart.
            UpdateStage.ReadyToApply when IsOlder(update.AvailableVersion, needs) =>
                $"{start} {update.AvailableVersion} is downloaded but is older than that: restart to install it, and {AppInfo.ProductName} then gets {needs}.",
            UpdateStage.ReadyToApply => $"{start} {update.AvailableVersion} is downloaded: restart to install it.",
            UpdateStage.UpToDate => $"{start} It has not reached the update feed yet; {AppInfo.ProductName} looks again every few minutes.",
            UpdateStage.Failed =>
                $"{start} Getting it failed ({update.Error}). Check the internet connection, then press Check for updates; {AppInfo.ProductName} also tries again every few minutes.",
            UpdateStage.NotInstalled => $"{start} This copy cannot update itself; download the new version.",
            _ => start,
        };
    }

    /// <summary>Whether a release (26.14.0) comes before the version needed; false for one that is not a plain version.</summary>
    private static bool IsOlder(string? release, Version needs) =>
        Version.TryParse(release, out var v)
        && new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) < new Version(needs.Major, needs.Minor, Math.Max(needs.Build, 0));

    /// <summary>The banner's button while a repository needs a newer app; null while the update is on its way.</summary>
    internal static string? TooOldAction(UpdateStatus update) => update.Stage switch
    {
        UpdateStage.Checking or UpdateStage.Downloading => null,
        UpdateStage.ReadyToApply => "Restart to update",
        UpdateStage.NotInstalled => "Download the new version",
        _ => "Check for updates",
    };

    /// <summary>The banner's button: restart into the downloaded update, or look for it now.</summary>
    [RelayCommand]
    private void UpdateNow()
    {
        switch (_updates.Status.Stage)
        {
            case UpdateStage.ReadyToApply:
                ApplyUpdate();
                break;
            case UpdateStage.NotInstalled:
                Shell.Open(AppInfo.RepositoryUrl + "/releases/latest");
                break;
            default:
                // Joins a check already running rather than starting a second.
                _ = _updates.CheckAsync();
                break;
        }
    }

    private void OnWorkChanged(object? sender, PropertyChangedEventArgs e)
    {
        IsWorking = _work.IsWorking;
        WorkingText = _work.WorkingText;
        Notice = _work.Notice;
    }

    /// <summary>
    /// Ends Claude and stops the tool server, while the UI thread still runs. A share still
    /// running gets a few seconds to finish; one that does not leaves its commit on this computer,
    /// and the next start shares it.
    /// </summary>
    public async Task ShutdownAsync()
    {
        _timer?.Stop();
        var sharing = Task.WhenAll(OpenRepositories().Select(r => r.Sync.WhenIdleAsync()));
        await Task.WhenAny(sharing, Task.Delay(TimeSpan.FromSeconds(6))).ConfigureAwait(true);
        await Chat.EndSessionAsync().ConfigureAwait(true);
        await _workspace.DisposeAsync().ConfigureAwait(true);
    }

    // -- areas -------------------------------------------------------------------------------

    [RelayCommand]
    private void ShowProjects() => Area = AppArea.Projects;

    [RelayCommand(CanExecute = nameof(HasQuotes))]
    private void ShowQuotes() => Area = AppArea.Quotes;

    [RelayCommand]
    private void ShowProtocols() => Area = AppArea.Protocols;

    // -- list --------------------------------------------------------------------------------

    partial void OnQueryChanged(string value) => ApplyFilter();

    partial void OnFilterChanged(QuoteFilter value) => ApplyFilter();

    partial void OnSelectedChanged(QuoteSummary? value) => ShowPreview();

    partial void OnShowCalculationChanged(bool value) => ShowPreview();

    /// <summary>Re-reads every area from this computer, without contacting GitHub.</summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        await Projects.ReloadAsync().ConfigureAwait(true);
        await Protocols.ReloadAsync().ConfigureAwait(true);
        // Each area re-reads its repository's config/app.yaml, which may have raised (or lowered)
        // the version it needs. The quotes reload does so for the quotes itself.
        ShowTooOld();
        await ReloadQuotesAsync().ConfigureAwait(true);
    }

    /// <summary>Re-reads the area of one repository, for example after a sync brought in others' work.</summary>
    private async Task ReloadAsync(RepositoryKind kind)
    {
        switch (kind)
        {
            case RepositoryKind.Projects:
                await Projects.ReloadAsync().ConfigureAwait(true);
                await Protocols.RefreshUsesAsync().ConfigureAwait(true);
                ShowTooOld();
                break;
            case RepositoryKind.Protocols:
                await Protocols.ReloadAsync().ConfigureAwait(true);
                ShowTooOld();
                break;
            default:
                await ReloadQuotesAsync().ConfigureAwait(true);
                break;
        }
    }

    private async Task ReloadQuotesAsync(string? select = null)
    {
        if (QuotesRepository is not { } repository)
        {
            return;
        }

        var keep = select ?? Selected?.QuoteNumber;
        try
        {
            var quotes = await _engine.ListAsync().ConfigureAwait(true);
            var modified = await ItemHistory.LastModifiedAsync(repository).ConfigureAwait(true);
            _all = [.. quotes.Select(q => q with { Modified = modified.TryGetValue(q.Folder, out var t) ? t : null })];
            var path = repository.Path;
            var snapshot = _all;
            await Task.Run(() => _search.Index(path, snapshot)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is EngineException or ToolMissingException or GitException)
        {
            Banner = $"The quotes could not be loaded: {ex.Message}";
            return;
        }

        // Loaded, so a failure's banner from an earlier try is out of date.
        Banner = null;
        repository.ReloadConfig();
        ShowTooOld();
        ApplyFilter();

        if (keep is not null && Quotes.FirstOrDefault(q => q.QuoteNumber == keep) is { } match)
        {
            Selected = match;
        }
        else if (keep is not null && _all.FirstOrDefault(q => q.QuoteNumber == keep) is { } hidden)
        {
            // The quote is filtered out (for example it just became sent): show everything.
            Filter = QuoteFilter.All;
            Selected = Quotes.FirstOrDefault(q => q.QuoteNumber == hidden.QuoteNumber);
        }

        ShowPreview();
    }

    private void ApplyFilter()
    {
        var selected = Selected?.QuoteNumber;
        Quotes.Clear();
        foreach (var quote in _search.Filter(_all, Query, Filter))
        {
            Quotes.Add(quote);
        }

        Selected = Quotes.FirstOrDefault(q => q.QuoteNumber == selected);
    }

    private void ShowPreview()
    {
        if (Selected is null || QuotesPath is null)
        {
            PreviewHtml = MarkdownRenderer.ToHtml(null, "Select a quote to see it here.");
            return;
        }

        var folder = Selected.FolderPath(QuotesPath);
        var file = ShowCalculation || Selected.IsHistorical ? "calculation.md" : "quote.md";
        var path = Path.Combine(folder, file);
        var text = File.Exists(path) ? File.ReadAllText(path) : null;
        PreviewHtml = MarkdownRenderer.ToHtml(text, $"{file} has not been generated yet.");
    }

    // -- actions -----------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task NewQuoteAsync()
    {
        var form = NewQuoteWindow.Ask(Application.Current.MainWindow);
        if (form is null)
        {
            return;
        }

        await PullFirstAsync().ConfigureAwait(true);
        await Chat.StartAsync(QuotesRepository!, form.Title, item: null, form.BuildPrompt(), isNew: true).ConfigureAwait(true);
    }

    private bool CanEdit() => !IsWorking && QuotesRepository is { AppTooOld: false };

    [RelayCommand(CanExecute = nameof(CanAskClaude))]
    private async Task AskClaudeAsync()
    {
        var quote = Selected!;
        if (quote.IsFrozen)
        {
            var answer = MessageBox.Show(
                $"{quote.QuoteNumber} has been {quote.Status}, so it cannot be changed. Make a revision ({quote.QuoteNumber}-R...) and change that instead?",
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return;
            }

            quote = await ReviseCoreAsync(quote).ConfigureAwait(true);
            if (quote is null)
            {
                return;
            }
        }

        var resume = Chat.HasEarlierConversation(RepositoryProfile.Quotes, quote.QuoteNumber) && MessageBox.Show(
            $"Continue your earlier conversation with Claude about {quote.QuoteNumber}? Choose No to start fresh.",
            AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        await PullFirstAsync().ConfigureAwait(true);
        var prompt = $"Use the revise-quote skill on quote {quote.QuoteNumber} ({quote.Folder}). "
            + "Ask me what I want to change with the ask_user tool, then make the change.";
        await Chat.StartAsync(QuotesRepository!, quote.QuoteNumber, quote.QuoteNumber, prompt, isNew: false, resume).ConfigureAwait(true);
    }

    private bool CanAskClaude() => CanEdit() && Selected is { IsHistorical: false, Error: null };

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var quote = Selected!;
        if (!ConfirmWindow.Ask(Application.Current.MainWindow, "Send this quote?",
                $"{quote.QuoteNumber}\n{quote.Client}\n{quote.Project}\n\n{quote.Total.ToString("C2", Us)} total, "
                + $"{quote.PerSample.ToString("C2", Us)} per sample\n\n"
                + "This writes the final PDF and spreadsheet, dates the quote today, and marks it sent. "
                + "It cannot be undone; later changes need a revision. You then email the PDF to the client yourself.",
                "Send"))
        {
            return;
        }

        SendResult? result = null;
        await _work.RunAsync($"Sending {quote.QuoteNumber}...", async () =>
        {
            await PullFirstAsync().ConfigureAwait(true);
            result = await _engine.SendAsync(quote.QuoteNumber, keepIssued: false).ConfigureAwait(true);
            await SaveAsync([quote.Folder], $"{quote.QuoteNumber}: sent").ConfigureAwait(true);
        }).ConfigureAwait(true);

        await ReloadQuotesAsync(quote.QuoteNumber).ConfigureAwait(true);
        if (result is not null)
        {
            var warnings = result.Warnings.Count == 0 ? "" : "\n\nNote: " + string.Join("; ", result.Warnings);
            if (MessageBox.Show($"{quote.QuoteNumber} is marked sent.{warnings}\n\nShow the PDF in its folder so you can attach it to your email?",
                    AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                Shell.Reveal(result.PdfPath);
            }
        }
    }

    private bool CanSend() => CanEdit() && CanSendSelected && Selected is { HasErrors: false };

    [RelayCommand(CanExecute = nameof(CanMarkAccepted))]
    private async Task MarkAcceptedAsync()
    {
        var quote = Selected!;
        var po = InputWindow.Ask(Application.Current.MainWindow, "Purchase order received",
            $"Purchase order number for {quote.QuoteNumber} (leave empty if there is none yet):");
        if (po is null)
        {
            return;
        }

        await ChangeStatusAsync(quote, QuoteStatusChange.Accepted, po).ConfigureAwait(true);
    }

    private bool CanMarkAccepted() => CanEdit() && Selected?.Status == "sent";

    [RelayCommand(CanExecute = nameof(CanMarkInvoiced))]
    private async Task MarkInvoicedAsync() => await ChangeStatusAsync(Selected!, QuoteStatusChange.Invoiced, null).ConfigureAwait(true);

    private bool CanMarkInvoiced() => CanEdit() && Selected?.Status == "accepted";

    [RelayCommand(CanExecute = nameof(CanMarkDeclined))]
    private async Task MarkDeclinedAsync()
    {
        if (MessageBox.Show($"Mark {Selected!.QuoteNumber} as declined by the client?", AppInfo.ProductName,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            await ChangeStatusAsync(Selected!, QuoteStatusChange.Declined, null).ConfigureAwait(true);
        }
    }

    private bool CanMarkDeclined() => CanEdit() && Selected?.Status is "draft" or "sent" or "accepted";

    private async Task ChangeStatusAsync(QuoteSummary quote, QuoteStatusChange change, string? po)
    {
        var word = change.ToString().ToLowerInvariant();
        await _work.RunAsync($"Marking {quote.QuoteNumber} {word}...", async () =>
        {
            await PullFirstAsync().ConfigureAwait(true);
            await _engine.SetStatusAsync(quote.QuoteNumber, change, po).ConfigureAwait(true);
            await SaveAsync([quote.Folder], $"{quote.QuoteNumber}: {word}{(string.IsNullOrWhiteSpace(po) ? "" : $" (PO {po.Trim()})")}").ConfigureAwait(true);
        }).ConfigureAwait(true);
        await ReloadQuotesAsync(quote.QuoteNumber).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRevise))]
    private async Task ReviseAsync()
    {
        var revised = await ReviseCoreAsync(Selected!).ConfigureAwait(true);
        if (revised is not null)
        {
            Selected = Quotes.FirstOrDefault(q => q.QuoteNumber == revised.QuoteNumber) ?? Selected;
        }
    }

    private bool CanRevise() => CanEdit() && Selected is { IsFrozen: true };

    private async Task<QuoteSummary?> ReviseCoreAsync(QuoteSummary quote)
    {
        QuoteSummary? revised = null;
        await _work.RunAsync($"Making a revision of {quote.QuoteNumber}...", async () =>
        {
            await PullFirstAsync().ConfigureAwait(true);
            revised = await _engine.ReviseAsync(quote.QuoteNumber).ConfigureAwait(true);
            await SaveAsync([quote.Folder, revised.Folder], $"{revised.QuoteNumber}: revision of {quote.QuoteNumber}").ConfigureAwait(true);
        }).ConfigureAwait(true);

        if (revised is not null)
        {
            Filter = QuoteFilter.Current;
            await ReloadQuotesAsync(revised.QuoteNumber).ConfigureAwait(true);
        }

        return revised;
    }

    [RelayCommand(CanExecute = nameof(CanDraftPdf))]
    private async Task DraftPdfAsync()
    {
        var quote = Selected!;
        string? path = null;
        await _work.RunAsync("Making a draft PDF...", async () =>
            path = await _engine.DraftPdfAsync(quote.QuoteNumber).ConfigureAwait(true)).ConfigureAwait(true);
        if (path is not null)
        {
            Shell.Open(path);
        }

        // The new draft PDF exists now; Open PDF can use it.
        OpenPdfCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Drafts only: a sent quote's PDF is final and is opened with Open PDF.</summary>
    private bool CanDraftPdf() => !IsWorking && Selected is { IsDraft: true, Error: null };

    /// <summary>
    /// Makes the statement of work (Exhibit A) priced at the sample counts the user confirms,
    /// saves and shares it with the quote, and opens it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMakeStatementOfWork))]
    private async Task StatementOfWorkAsync()
    {
        var quote = Selected!;
        var replaces = QuotesPath is not null && quote.ExistingSow(QuotesPath) is not null
            ? " It replaces the statement of work already in the quote folder." : "";
        var answer = InputWindow.Ask(Application.Current.MainWindow, "Statement of work",
            $"Price {quote.QuoteNumber} at these sample counts (up to six, separated by commas). The quote's own count, "
            + $"{quote.StudySamples:0.##}, prices exactly as the quote; other counts keep its scope.{replaces}",
            string.Join(", ", quote.DefaultSowCounts()), "Make it");
        if (answer is null)
        {
            return;
        }

        var counts = ParseCounts(answer);
        if (counts is null)
        {
            MessageBox.Show("Give whole numbers of samples separated by commas, for example 20, 40, 60, 80.",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string? path = null;
        await _work.RunAsync($"Making the statement of work for {quote.QuoteNumber}...", async () =>
        {
            await PullFirstAsync().ConfigureAwait(true);
            path = await _engine.StatementOfWorkAsync(quote.QuoteNumber, counts).ConfigureAwait(true);
            // Shared before it opens: a file open in another program cannot be replaced by a sync.
            await SaveAsync([quote.Folder], $"{quote.QuoteNumber}: statement of work", waitForGitHub: true).ConfigureAwait(true);
        }).ConfigureAwait(true);

        await ReloadQuotesAsync(quote.QuoteNumber).ConfigureAwait(true);
        if (path is not null)
        {
            Shell.Open(path);
        }
    }

    /// <summary>Not for historical estimates, which are records rather than quotes.</summary>
    private bool CanMakeStatementOfWork() => CanEdit() && Selected is { IsHistorical: false, HasErrors: false };

    /// <summary>"20, 40 60" as [20, 40, 60]; null when anything is not a positive whole number.</summary>
    internal static IReadOnlyList<int>? ParseCounts(string text)
    {
        var parts = text.Split([',', ' ', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var counts = new List<int>();
        foreach (var part in parts)
        {
            if (!int.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1)
            {
                return null;
            }

            counts.Add(n);
        }

        return counts.Count == 0 ? null : [.. counts.Distinct().Order()];
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenFolder() => Shell.Open(Selected!.FolderPath(QuotesPath!));

    /// <summary>The sent PDF, or for a draft the latest draft PDF.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenPdf))]
    private void OpenPdf() => Shell.Open(Selected!.ExistingPdf(QuotesPath!)!);

    private bool CanOpenPdf() => QuotesPath is not null && Selected?.ExistingPdf(QuotesPath) is not null;

    [RelayCommand(CanExecute = nameof(CanOpenSpreadsheet))]
    private void OpenSpreadsheet() => Shell.Open(Selected!.ExistingSpreadsheet(QuotesPath!)!);

    private bool CanOpenSpreadsheet() => QuotesPath is not null && Selected?.ExistingSpreadsheet(QuotesPath) is not null;

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void OpenOnGitHub() =>
        Shell.Open($"{RepositoryProfile.Quotes.Url}/tree/main/{Uri.EscapeDataString(Selected!.Folder).Replace("%2F", "/", StringComparison.Ordinal)}");

    /// <summary>Syncs every open repository: brings in others' work and shares this computer's.</summary>
    [RelayCommand(CanExecute = nameof(CanSyncNow))]
    private async Task SyncNowAsync()
    {
        await _work.RunAsync("Syncing with GitHub...", async () =>
        {
            foreach (var repository in OpenRepositories().ToList())
            {
                var result = await repository.Sync.SyncAsync().ConfigureAwait(true);
                await (repository.Profile.Kind switch
                {
                    RepositoryKind.Projects => Projects.HandleSaveResultAsync(result),
                    RepositoryKind.Protocols => Protocols.HandleSaveResultAsync(result),
                    _ => HandleSaveResultAsync(result),
                }).ConfigureAwait(true);
            }
        }).ConfigureAwait(true);
        await RefreshChecksAsync().ConfigureAwait(true);
    }

    private bool CanSyncNow() => !IsWorking && OpenRepositories().Any();

    /// <summary>
    /// Lists what was changed in the projects outside the app and saves what the person chooses.
    /// Sync now never commits: it shares saved work, and a change nobody chose stays unsaved.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSaveUnsaved))]
    private async Task SaveUnsavedAsync()
    {
        // Claude's turn in the app saves its own changes when it ends; until then they are half done.
        if (Chat.IsBusy)
        {
            MessageBox.Show("Wait until Claude finishes in the chat; what it changes there is saved when it does.", AppInfo.ProductName);
            return;
        }

        await Projects.SaveOutsideChangesAsync().ConfigureAwait(true);
    }

    private bool CanSaveUnsaved() => !IsWorking;

    [RelayCommand]
    private async Task OpenSetupAsync()
    {
        SetupWindow.Show(Application.Current.MainWindow, App.Services);
        if (OpenRepositories().Any())
        {
            await StartWorkingAsync().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ApplyUpdate()
    {
        if (Chat.IsBusy || IsWorking)
        {
            MessageBox.Show("Wait until the current work finishes, then restart to update.", AppInfo.ProductName);
            return;
        }

        if (_updates.Status is { Stage: UpdateStage.ReadyToApply, Error: { } why }
            && MessageBox.Show(why + "\n\nTry again now?", AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning)
                != MessageBoxResult.Yes)
        {
            return;
        }

        _updates.ApplyAndRestart();
    }

    [RelayCommand]
    private void OpenCheck()
    {
        if (CheckUrl is not null)
        {
            Shell.Open(CheckUrl);
        }
    }

    [RelayCommand]
    private void OpenLogs() => Shell.Open(App.Services.GetService(typeof(AppPaths)) is AppPaths p ? p.LogDirectory : ".");

    // -- Claude ------------------------------------------------------------------------------

    /// <summary>Saves and syncs what Claude changed when it finishes a turn, in the repository it worked in.</summary>
    private async Task OnClaudeTurnCompletedAsync(ChatTurnResult turn)
    {
        if (turn.Repository.Profile.Kind == RepositoryKind.Projects)
        {
            await Projects.OnClaudeTurnCompletedAsync(turn).ConfigureAwait(true);
            return;
        }

        if (turn.Repository.Profile.Kind == RepositoryKind.Protocols)
        {
            await Protocols.OnClaudeTurnCompletedAsync(turn).ConfigureAwait(true);
            return;
        }

        var repository = turn.Repository;
        var root = repository.Profile.RootFolder + "/";
        var number = turn.Report?.QuoteNumber ?? turn.Item;
        var status = await repository.Sync.RefreshAsync(fetch: false).ConfigureAwait(true);
        var changed = status.Changes.Where(c => c.StartsWith(root, StringComparison.Ordinal)).ToList();
        var outside = status.Changes.Where(c => !c.StartsWith(root, StringComparison.Ordinal)).ToList();

        // Files outside the quotes folder (the engine, templates, rates) change how every quote is
        // built. A quote built with an engine change that stays on this computer fails GitHub's
        // check, so an approver is asked whether to share them too; anyone else keeps them local.
        var shareOutside = false;
        if (outside.Count > 0)
        {
            var list = string.Join("\n", outside.Select(f => "- " + f));
            shareOutside = _workspace.CanSend && MessageBox.Show(
                $"Claude also changed files outside the quotes folder:\n\n{list}\n\nThese change how quotes are built, for everyone. "
                + "Save and share them too? Choose No to keep them on this computer only; a quote that depends on them will then fail GitHub's check.",
                AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            if (!shareOutside)
            {
                Chat.Items.Add(new NoticeItem(
                    "Claude also changed files outside the quotes folder. They were kept on this computer and not shared: " + string.Join(", ", outside),
                    isError: true));
            }
        }

        if (changed.Count > 0 || shareOutside)
        {
            var verb = turn.IsNew ? "draft" : "changed";
            string[] paths = shareOutside ? [repository.Profile.RootFolder, .. outside] : [repository.Profile.RootFolder];
            await _work.RunAsync("Saving Claude's changes...", async () =>
                await SaveAsync(paths, $"{number ?? "Quotes"}: {verb} with Claude", waitForGitHub: true).ConfigureAwait(true)).ConfigureAwait(true);
            Chat.Items.Add(new NoticeItem("Saved and shared.", isError: false));
        }

        await ReloadQuotesAsync(number).ConfigureAwait(true);
    }

    /// <summary>
    /// Tells the chat when the quote, project or protocol on screen is not the one its conversation
    /// is about, so a message about one does not go to the conversation about the other.
    /// </summary>
    private void CheckConversation() => Chat.Mismatch = FindMismatch();

    private ConversationMismatch? FindMismatch()
    {
        if (!Chat.IsOpen || Chat.Repository is not { } repository || Chat.Item is not { } item)
        {
            return null;
        }

        (RepositoryKind Kind, string Item, string Label, IRelayCommand Talk)? viewed = Area switch
        {
            AppArea.Protocols when Protocols.Selected is { } p => (RepositoryKind.Protocols, p.Id, ShortName(p.Protocol), Protocols.AskClaudeCommand),
            AppArea.Projects when Projects.Selected is { } r => (RepositoryKind.Projects, r.Name, r.Name, Projects.AskClaudeCommand),
            AppArea.Quotes when Selected is { } q => (RepositoryKind.Quotes, q.QuoteNumber, q.QuoteNumber, AskClaudeCommand),
            _ => null,
        };
        if (viewed is not { } v || (v.Kind == repository.Profile.Kind && string.Equals(v.Item, item, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var about = repository.Profile.Kind == RepositoryKind.Protocols
            && Protocols.Find(item) is { } protocol ? ShortName(protocol) : item;
        return new ConversationMismatch(about, v.Label, v.Talk);
    }

    /// <summary>What people call a protocol at the bench (Bead EV capture), or its title.</summary>
    private static string ShortName(Core.Protocols.ProtocolSummary p) =>
        string.IsNullOrWhiteSpace(p.ShortTitle) ? p.DisplayTitle : p.ShortTitle!;

    // -- helpers -----------------------------------------------------------------------------

    /// <summary>
    /// Brings in others' quotes before changing anything (see <see cref="WorkTracker.PullFirstAsync"/>).
    /// A sync that brings in commits reloads the list itself (RepositoryUpdated).
    /// </summary>
    private async Task PullFirstAsync()
    {
        if (await WorkTracker.PullFirstAsync(QuotesRepository!).ConfigureAwait(true) is { } result)
        {
            await HandleSaveResultAsync(result).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Commits the change on this computer and shares it with GitHub in the background, or, with
    /// <paramref name="waitForGitHub"/>, before returning (after a Claude turn, which then says
    /// "Saved and shared").
    /// </summary>
    private async Task SaveAsync(IReadOnlyList<string> paths, string message, bool waitForGitHub = false)
    {
        var repository = QuotesRepository!;
        if (waitForGitHub)
        {
            await HandleSaveResultAsync(await repository.Sync.SaveAsync(paths, message).ConfigureAwait(true)).ConfigureAwait(true);
            return;
        }

        var result = await repository.Sync.SaveLocallyAsync(paths, message).ConfigureAwait(true);
        if (!result.Succeeded)
        {
            await HandleSaveResultAsync(result).ConfigureAwait(true);
        }
        else if (result.Committed)
        {
            _ = ShareAsync(repository);
        }
    }

    private async Task ShareAsync(Repository repository)
    {
        if (await WorkTracker.ShareInBackgroundAsync(repository).ConfigureAwait(true) is { Succeeded: false } problem)
        {
            await HandleSaveResultAsync(problem).ConfigureAwait(true);
        }
    }

    private async Task HandleSaveResultAsync(SaveResult result)
    {
        if (await WorkTracker.HandleSaveResultAsync(QuotesRepository!, result).ConfigureAwait(true) is not { } aside)
        {
            return;
        }

        await ReloadQuotesAsync().ConfigureAwait(true);
        if (aside.Item is { } quote)
        {
            var prompt = $"My change to quote {quote} conflicted with someone else's change, so my version was set aside on the local git branch {aside.Branch}. "
                + $"Use `git show {aside.Branch}` to see what I changed, then use the revise-quote skill to apply the same change to the current version of {quote}. "
                + "If their change and mine disagree, ask me which to keep.";
            await Chat.StartAsync(QuotesRepository!, $"Redo my change to {quote}", quote, prompt, isNew: false).ConfigureAwait(true);
        }
    }

    private void ShowSync(RepositoryKind kind, SyncStatus status)
    {
        _syncStatus[kind] = status;
        SyncProblem = _syncStatus.Values.Any(s => s.State is SyncState.Conflict or SyncState.Error or SyncState.Offline);

        SyncText = SyncSummary(_syncStatus);
        UnsavedText = UnsavedLink(_syncStatus);
    }

    /// <summary>
    /// The status bar's link to save the projects' unsaved changes, while there are some and no save
    /// or sync is running (then the files are the app's own, about to be committed).
    /// </summary>
    internal static string? UnsavedLink(IReadOnlyDictionary<RepositoryKind, SyncStatus> statuses) =>
        statuses.TryGetValue(RepositoryKind.Projects, out var projects)
        && projects.Changes.Count > 0 && projects.State is not (SyncState.Syncing or SyncState.Conflict)
            ? "Review and save unsaved changes..."
            : null;

    /// <summary>The areas in the order the toolbar shows them, which the status bar follows.</summary>
    internal static readonly RepositoryKind[] AreaOrder = [RepositoryKind.Projects, RepositoryKind.Protocols, RepositoryKind.Quotes];

    /// <summary>The status bar's sync text: one status as it is, or each repository's, in toolbar order.</summary>
    internal static string SyncSummary(IReadOnlyDictionary<RepositoryKind, SyncStatus> statuses)
    {
        static string Describe(SyncStatus s)
        {
            var when = s.State == SyncState.UpToDate && s.LastSynced is { } t ? $" (synced {t:h:mm tt})" : "";
            return $"{s.Message ?? s.State.ToString()}{when}";
        }

        return statuses.Count == 1
            ? Describe(statuses.Values.Single())
            : string.Join("     ", statuses.OrderBy(p => Array.IndexOf(AreaOrder, p.Key)).Select(p => $"{p.Key}: {Describe(p.Value)}"));
    }

    private async Task RefreshChecksAsync()
    {
        foreach (var repository in OpenRepositories().ToList())
        {
            try
            {
                _checks[repository.Profile.Kind] = await _gh.GetLatestCheckAsync(repository.Profile.GitHubName).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is ToolMissingException or System.Text.Json.JsonException)
            {
                _checks[repository.Profile.Kind] = null;
            }
        }

        var failed = _checks.Where(c => c.Value?.Failed == true).Select(c => (Kind: c.Key, Run: c.Value!)).FirstOrDefault();
        var running = _checks.Values.FirstOrDefault(r => r?.InProgress == true);
        var any = _checks.Values.OfType<CheckRun>().ToList();
        CheckFailed = failed.Run is not null;
        CheckUrl = failed.Run?.Url ?? running?.Url ?? any.FirstOrDefault()?.Url;
        CheckText = failed.Run is not null
            ? $"Checks failed on GitHub for the {failed.Kind.ToString().ToLowerInvariant()} (click for details)"
            : running is not null ? "Checks running on GitHub"
            : any.Count > 0 && any.All(r => r.Passed) ? "Checks passed"
            : null;
    }

    private void ShowUpdate(UpdateStatus status)
    {
        UpdateReady = status.Stage == UpdateStage.ReadyToApply;
        UpdateText = UpdateTextFor(status);
        // Only the banner's words: this runs at every percent of a download, and which
        // repositories need what has not changed.
        ShowUpdateBanner();
    }

    /// <summary>The update button's text; after a restart that did not install the update, it says so.</summary>
    internal static string? UpdateTextFor(UpdateStatus status) => status.Stage switch
    {
        UpdateStage.Downloading => $"Downloading update {status.AvailableVersion} ({status.DownloadPercent}%)",
        UpdateStage.ReadyToApply when status.Error is not null => $"Update {status.AvailableVersion} did not install: see why",
        UpdateStage.ReadyToApply => $"Update {status.AvailableVersion} ready: restart to install",
        _ => null,
    };
}
