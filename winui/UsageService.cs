using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FluentAgentBar;

public sealed class UsageService : IDisposable
{
    private static readonly TimeSpan ProfileTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProcessExitGrace = TimeSpan.FromMilliseconds(750);

    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private readonly object _loopLock = new();
    private readonly object _processLock = new();
    private readonly HashSet<Process> _activeProcesses = [];
    private readonly ClaudeUsageService _claudeUsageService = new();
    private readonly GeminiUsageService _geminiUsageService = new();
    private readonly CursorUsageService _cursorUsageService = new();
    private readonly GrokUsageService _grokUsageService = new();
    private readonly OpenCodeGoUsageService _openCodeGoUsageService = new();
    private readonly PluginUsageService _pluginUsageService = new();
    private readonly ModelPricingCatalog _pricingCatalog;
    private readonly TokenStatsService _tokenStatsService;
    private readonly OpenCodeGoTokenStatsService _openCodeGoTokenStatsService;
    private readonly Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> _fetchCodexProfileAsync;
    private readonly Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> _fetchClaudeProfileAsync;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _disposed;

    public event EventHandler? Updated;

    public IReadOnlyList<ProviderUsage> Providers { get; private set; } = MockUsageData.CreateProviders();
    public DateTimeOffset? LastRefresh { get; private set; }

    public UsageService()
    {
        _fetchCodexProfileAsync = FetchCodexProfileAsync;
        _fetchClaudeProfileAsync = FetchClaudeProfileAsync;
        _pricingCatalog = ModelPricingCatalog.CreateDefault();
        _tokenStatsService = new TokenStatsService(_pricingCatalog);
        _openCodeGoTokenStatsService = new OpenCodeGoTokenStatsService(_pricingCatalog);
        AppConfigStore.Changed += OnConfigChanged;
    }

    internal UsageService(
        Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> fetchCodexProfileAsync,
        Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> fetchClaudeProfileAsync)
    {
        _fetchCodexProfileAsync = fetchCodexProfileAsync;
        _fetchClaudeProfileAsync = fetchClaudeProfileAsync;
        _pricingCatalog = ModelPricingCatalog.BuiltIn;
        _tokenStatsService = new TokenStatsService(_pricingCatalog);
        _openCodeGoTokenStatsService = new OpenCodeGoTokenStatsService(_pricingCatalog, null, () => null);
        AppConfigStore.Changed += OnConfigChanged;
    }

    public void Start()
    {
        RestartLoop(fetchImmediately: true);
    }

    public Task<IReadOnlyList<ProviderUsage>> FetchAsync(bool retryAntigravityLogin = false)
    {
        return FetchAndPublishAsync(CancellationToken.None, retryAntigravityLogin);
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        RestartLoop(fetchImmediately: true);
    }

    private void RestartLoop(bool fetchImmediately)
    {
        CancellationTokenSource nextCts = new();
        CancellationTokenSource? previousCts;

        lock (_loopLock)
        {
            if (_disposed)
            {
                nextCts.Dispose();
                return;
            }

            previousCts = _loopCts;
            _loopCts = nextCts;
            _loopTask = Task.Run(() => RunLoopAsync(nextCts.Token, fetchImmediately));
        }

        previousCts?.Cancel();
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken, bool fetchImmediately)
    {
        try
        {
            if (fetchImmediately)
            {
                await FetchAndPublishAsync(cancellationToken);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                AppConfig config = AppConfigStore.Load();
                TimeSpan interval = TimeSpan.FromSeconds(Math.Clamp(config.RefreshIntervalSeconds, 30, 3600));
                await Task.Delay(interval, cancellationToken);
                await FetchAndPublishAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    private async Task<IReadOnlyList<ProviderUsage>> FetchAndPublishAsync(
        CancellationToken cancellationToken, bool retryAntigravityLogin = false)
    {
        await _fetchLock.WaitAsync(cancellationToken);
        try
        {
            AppConfig config = AppConfigStore.Load();
            Task<(TokenReport? codex, TokenReport? claude)> tokenStatsTask = ComputeTokenStatsSafelyAsync(config);
            Task<TokenReport?> openCodeGoTokensTask = ComputeOpenCodeGoTokenStatsSafelyAsync(config);
            IReadOnlyList<ProviderUsage> providers = await FetchProvidersAsync(config, cancellationToken, retryAntigravityLogin);
            (TokenReport? codexTokens, TokenReport? claudeTokens) = await tokenStatsTask;
            TokenReport? openCodeGoTokens = await openCodeGoTokensTask;
            providers = AttachTokenStats(providers, codexTokens, claudeTokens, openCodeGoTokens);

            Providers = providers;
            LastRefresh = DateTimeOffset.Now;
            Updated?.Invoke(this, EventArgs.Empty);
            return providers;
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    internal async Task<IReadOnlyList<ProviderUsage>> FetchProvidersAsync(
        AppConfig config, CancellationToken cancellationToken, bool retryAntigravityLogin = false)
    {
        List<ProviderUsage> providers = [];
        List<ProfileConfig> enabledProfiles = config.Profiles
            .Where(profile => profile.Enabled)
            .ToList();

        List<ProfileUsage> codexProfiles = await FetchProfileGroupAsync(
            enabledProfiles.Where(profile => AppConfigStore.IsProvider(profile, "codex")),
            _fetchCodexProfileAsync,
            MockUsageData.CodexAccentColor,
            cancellationToken);

        if (codexProfiles.Count > 0)
        {
            providers.Add(new ProviderUsage("Codex", "C", codexProfiles));
        }

        List<ProfileUsage> claudeProfiles = await FetchProfileGroupAsync(
            enabledProfiles.Where(profile => AppConfigStore.IsProvider(profile, "claude")),
            _fetchClaudeProfileAsync,
            MockUsageData.ClaudeAccentColor,
            cancellationToken);

        if (claudeProfiles.Count > 0)
        {
            providers.Add(new ProviderUsage("Claude", "A", claudeProfiles));
        }

        await AddExternalProviderAsync(providers, enabledProfiles, "gemini", "G",
            (ProfileConfig profile, CancellationToken token) => _geminiUsageService.FetchAsync(profile, token, retryAntigravityLogin), cancellationToken);
        await AddExternalProviderAsync(providers, enabledProfiles, "cursor", "U",
            (home, token) => _cursorUsageService.FetchAsync(home, token), cancellationToken);
        await AddExternalProviderAsync(providers, enabledProfiles, "grok", "X",
            (home, token) => _grokUsageService.FetchAsync(home, token), cancellationToken);
        await AddExternalProviderAsync(providers, enabledProfiles, "opencodego", "O",
            (home, token) => _openCodeGoUsageService.FetchAsync(home, token), cancellationToken);

        // CodexBar plugin providers, in catalog order, only those with an enabled profile.
        List<string> pluginProviders = enabledProfiles
            .Select(profile => AppConfigStore.NormalizeProvider(profile.Provider))
            .Where(provider => provider.StartsWith(PluginCatalog.IdPrefix, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(provider => provider, StringComparer.Ordinal)
            .ToList();
        foreach (string provider in pluginProviders)
        {
            string badge = AppConfigStore.DisplayNameFor(provider)[..1].ToUpperInvariant();
            await AddExternalProviderAsync(providers, enabledProfiles, provider, badge,
                (profile, token) => _pluginUsageService.FetchAsync(profile, token), cancellationToken);
        }

        return providers;
    }

    // Gemini, Cursor, Grok and OpenCode Go share one shape: a provider-neutral snapshot that
    // is mapped onto ProfileUsage here so the fetchers stay UI-free.
    private static Task AddExternalProviderAsync(
        List<ProviderUsage> providers,
        IEnumerable<ProfileConfig> enabledProfiles,
        string provider,
        string badge,
        Func<string, CancellationToken, Task<ProviderUsageSnapshot>> fetchSnapshotAsync,
        CancellationToken cancellationToken)
    {
        return AddExternalProviderAsync(providers, enabledProfiles, provider, badge,
            (ProfileConfig profile, CancellationToken token) => fetchSnapshotAsync(profile.Home, token), cancellationToken);
    }

    private static async Task AddExternalProviderAsync(
        List<ProviderUsage> providers,
        IEnumerable<ProfileConfig> enabledProfiles,
        string provider,
        string badge,
        Func<ProfileConfig, CancellationToken, Task<ProviderUsageSnapshot>> fetchSnapshotAsync,
        CancellationToken cancellationToken)
    {
        Windows.UI.Color accent = MockUsageData.AccentColorFor(provider);
        List<ProfileUsage> profiles = await FetchProfileGroupAsync(
            enabledProfiles.Where(profile => AppConfigStore.IsProvider(profile, provider)),
            (profile, token) => FetchExternalProfileAsync(profile, fetchSnapshotAsync, accent, token),
            accent,
            cancellationToken);

        if (profiles.Count > 0)
        {
            if (provider == "gemini" && profiles.Any(p => !string.IsNullOrEmpty(p.Email)))
            {
                try
                {
                    AntigravitySelection selection = await AntigravityAccountService.Default.SelectionAsync(cancellationToken);
                    profiles = profiles.Select(p => p with
                    {
                        IsActiveGeminiAccount = AntigravityAccountService.SameEmail(selection.ActiveEmail, p.Email),
                        HasGeminiSelection = selection.Selectable.Contains(p.Email)
                    }).ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A missing switcher must never hide valid quota readings.
                    Debug.WriteLine(ex.GetType().Name);
                }
            }

            IReadOnlyList<DailyTokenStats>? history = MergeDailyHistory(profiles);
            providers.Add(new ProviderUsage(AppConfigStore.DisplayNameFor(provider), badge, profiles)
            {
                History = history,
                Tokens = history?.LastOrDefault(day => day.Date == DateTime.Today)?.Stats
            });
        }
    }

    // Groups made only of detail rows become collapsible sections of the
    // first group with bars or a note. When there is no such group the rows
    // are all there is to show, so they stay as plain, always-visible groups.
    internal static List<QuotaGroupUsage> FoldDetailSections(List<QuotaGroupUsage> groups)
    {
        int anchor = groups.FindIndex(group => group.Windows.Count > 0 || !string.IsNullOrWhiteSpace(group.Note));
        if (anchor < 0)
        {
            return groups;
        }

        List<QuotaGroupUsage> detailOnly = groups
            .Where(group => group.Windows.Count == 0 && string.IsNullOrWhiteSpace(group.Note) && group.Rows.Count > 0)
            .ToList();
        if (detailOnly.Count == 0)
        {
            return groups;
        }

        List<QuotaGroupUsage> folded = groups.Where(group => !detailOnly.Contains(group)).ToList();
        int index = folded.IndexOf(groups[anchor]);
        folded[index] = folded[index] with
        {
            Sections = detailOnly.Select(group => new QuotaDetailSection(group.Name, group.Rows)).ToList()
        };
        return folded;
    }

    // Sums the profiles' provider-reported days into one chart (same currency
    // within a provider).
    internal static IReadOnlyList<DailyTokenStats>? MergeDailyHistory(IEnumerable<ProfileUsage> profiles)
    {
        List<IReadOnlyList<DailyTokenStats>> histories = profiles
            .Select(profile => profile.DailyHistory)
            .OfType<IReadOnlyList<DailyTokenStats>>()
            .Where(history => history.Count > 0)
            .ToList();
        if (histories.Count == 0)
        {
            return null;
        }

        string symbol = histories[0][0].Stats.CurrencySymbol;
        return histories
            .SelectMany(history => history)
            .GroupBy(day => day.Date)
            .OrderBy(group => group.Key)
            .Select(group => new DailyTokenStats(group.Key, new TokenStats(
                group.Sum(day => day.Stats.InputTokens),
                group.Sum(day => day.Stats.OutputTokens),
                group.Sum(day => day.Stats.CacheReadTokens),
                group.Sum(day => day.Stats.CacheCreationTokens),
                group.Sum(day => day.Stats.CostUsd),
                0,
                symbol)))
            .ToList();
    }

    private static async Task<ProfileUsage> FetchExternalProfileAsync(
        ProfileConfig profile,
        Func<ProfileConfig, CancellationToken, Task<ProviderUsageSnapshot>> fetchSnapshotAsync,
        Windows.UI.Color accent,
        CancellationToken cancellationToken)
    {
        ProviderUsageSnapshot snapshot;
        try
        {
            snapshot = await fetchSnapshotAsync(profile, cancellationToken);
        }
        catch (ProviderLoginRequiredException ex)
        {
            ProviderDiagnostics.Record(profile.Provider, profile.Label, ex);
            if (ex.Message == GeminiUsageService.VerificationHint)
            {
                return Unavailable(profile, accent, "Verify") with { StatusHint = ex.Message };
            }

            return AppConfigStore.IsPluginProvider(profile.Provider) || AppConfigStore.IsProvider(profile, "gemini")
                ? Unavailable(profile, accent, "Login Required") with { StatusHint = ex.Message }
                : Unavailable(profile, accent, "Login Required");
        }
        catch (ProviderStatusException ex)
        {
            ProviderDiagnostics.Record(profile.Provider, profile.Label, ex);
            return Unavailable(profile, accent) with { StatusHint = ex.Message };
        }
        catch (ProviderUpdateRequiredException ex)
        {
            ProviderDiagnostics.Record(profile.Provider, profile.Label, ex);
            return Unavailable(profile, accent, "Update Required") with { StatusHint = ex.Message };
        }

        return MapExternalSnapshot(profile, snapshot, accent);
    }

    internal static ProfileUsage MapExternalSnapshot(
        ProfileConfig profile,
        ProviderUsageSnapshot snapshot,
        Windows.UI.Color accent)
    {
        List<QuotaGroupUsage> groups = snapshot.Groups
            .Where(group => group.Windows.Count > 0 || group.Rows.Count > 0 || !string.IsNullOrWhiteSpace(group.Note))
            .Select(group => new QuotaGroupUsage(
                group.Name,
                group.Windows
                    .Select(window => new QuotaWindowUsage(
                        window.Label,
                        Math.Clamp(window.RemainingPercent, 0, 100),
                        true,
                        window.ResetAt,
                        accent))
                    .ToList())
            {
                Note = group.Note,
                Rows = group.Rows.Select(row => new QuotaDetailRow(row.Label, row.Value)).ToList()
            })
            .ToList();

        groups = FoldDetailSections(groups);
        IReadOnlyList<QuotaWindowUsage> firstWindows = groups.FirstOrDefault()?.Windows ?? [];
        QuotaWindowUsage? primary = firstWindows.ElementAtOrDefault(0);
        QuotaWindowUsage? secondary = firstWindows.ElementAtOrDefault(1);

        return new ProfileUsage(
            profile.Label,
            snapshot.Email,
            snapshot.Plan,
            primary?.RemainingPercent ?? 0,
            secondary?.RemainingPercent ?? 0,
            groups.Count > 0,
            accent)
        {
            Provider = profile.Provider,
            Home = profile.Home,
            HasPrimaryQuota = primary is not null,
            HasWeeklyQuota = secondary is not null,
            PrimaryQuotaLabel = primary?.Label ?? string.Empty,
            WeeklyQuotaLabel = secondary?.Label ?? string.Empty,
            PrimaryResetAt = primary?.ResetAt,
            WeeklyResetAt = secondary?.ResetAt,
            QuotaGroups = groups.Count > 0 ? groups : null,
            DailyHistory = snapshot.Daily.Count == 0
                ? null
                : snapshot.Daily
                    .Select(day => new DailyTokenStats(
                        day.Date,
                        new TokenStats(day.InputTokens, day.OutputTokens, day.CachedTokens, 0, day.Cost, 0, snapshot.CurrencySymbol)))
                    .ToList()
        };
    }

    private static async Task<List<ProfileUsage>> FetchProfileGroupAsync(
        IEnumerable<ProfileConfig> profiles,
        Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> fetchAsync,
        Windows.UI.Color unavailableAccentColor,
        CancellationToken cancellationToken)
    {
        List<ProfileConfig> orderedProfiles = profiles.ToList();
        cancellationToken.ThrowIfCancellationRequested();

        Task<ProfileUsage>[] tasks = orderedProfiles
            .Select(profile => FetchProfileSafelyAsync(profile, fetchAsync, unavailableAccentColor, cancellationToken))
            .ToArray();

        ProfileUsage[] usages = await Task.WhenAll(tasks);
        return [.. usages];
    }

    private static async Task<ProfileUsage> FetchProfileSafelyAsync(
        ProfileConfig profile,
        Func<ProfileConfig, CancellationToken, Task<ProfileUsage>> fetchAsync,
        Windows.UI.Color unavailableAccentColor,
        CancellationToken cancellationToken)
    {
        try
        {
            return await fetchAsync(profile, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ProviderDiagnostics.Record(profile.Provider, profile.Label, ex);
            return Unavailable(profile, unavailableAccentColor);
        }
    }

    private async Task<(TokenReport? codex, TokenReport? claude)> ComputeTokenStatsSafelyAsync(AppConfig config)
    {
        try
        {
            return await _tokenStatsService.ComputeAsync(config);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return (null, null);
        }
    }

    // opencode keeps one local history per machine, so it is read once and
    // only while an OpenCode Go profile is enabled.
    private async Task<TokenReport?> ComputeOpenCodeGoTokenStatsSafelyAsync(AppConfig config)
    {
        if (!config.Profiles.Any(profile => profile.Enabled && AppConfigStore.IsProvider(profile, "opencodego")))
        {
            return null;
        }

        try
        {
            return await _openCodeGoTokenStatsService.ComputeAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    private static IReadOnlyList<ProviderUsage> AttachTokenStats(
        IReadOnlyList<ProviderUsage> providers,
        TokenReport? codexTokens,
        TokenReport? claudeTokens,
        TokenReport? openCodeGoTokens = null)
    {
        List<ProviderUsage> updatedProviders = [];
        foreach (ProviderUsage original in providers)
        {
            ProviderUsage provider = original;
            TokenReport? report = null;
            if (string.Equals(provider.Name, "Codex", StringComparison.OrdinalIgnoreCase))
            {
                report = codexTokens;
            }
            else if (string.Equals(provider.Name, "Claude", StringComparison.OrdinalIgnoreCase))
            {
                report = claudeTokens;
            }
            else if (string.Equals(provider.Name, AppConfigStore.DisplayNameFor("opencodego"), StringComparison.OrdinalIgnoreCase))
            {
                report = openCodeGoTokens;
                double allowance = openCodeGoTokens?.QuotaAllowanceUsd ?? OpenCodeGoUsageService.DefaultMonthlyAllowanceUsd;
                provider = provider with
                {
                    Profiles = provider.Profiles.Select(profile => WithGoSpendNotes(profile, allowance)).ToList()
                };
            }

            updatedProviders.Add(report is null
                ? provider
                : provider with { Tokens = report.Today, History = report.Daily });
        }

        return updatedProviders;
    }

    internal static ProfileUsage WithGoSpendNotes(ProfileUsage profile, double monthlyAllowanceUsd)
    {
        if (profile.QuotaGroups is null)
        {
            return profile;
        }

        return profile with
        {
            QuotaGroups = profile.QuotaGroups
                .Select(group => group with
                {
                    Note = OpenCodeGoUsageService.SpendNote(
                        UsedPercent(group, "Weekly"),
                        UsedPercent(group, "Monthly"),
                        monthlyAllowanceUsd)
                })
                .ToList()
        };

        static int? UsedPercent(QuotaGroupUsage group, string label)
        {
            QuotaWindowUsage? window = group.Windows.FirstOrDefault(window =>
                window.IsAvailable && string.Equals(window.Label, label, StringComparison.Ordinal));
            return window is null ? null : 100 - window.RemainingPercent;
        }
    }

    private async Task<ProfileUsage> FetchCodexProfileAsync(ProfileConfig profile, CancellationToken cancellationToken)
    {
        string codexHome = Environment.ExpandEnvironmentVariables(profile.Home);

        try
        {
            EnsureCodexProfileHome(codexHome);
            CodexAccountSwitchService.TrySynchronizeProfileAuthFromCodexHome(
                profile,
                CodexAccountSwitchService.GetDefaultCodexHome());
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            return Unavailable(profile);
        }

        List<string> stdoutLines = [];
        StringBuilder stderr = new();
        TaskCompletionSource<bool> rateLimitsResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using Process process = new()
        {
            StartInfo = CreateCodexAppServerStartInfo(codexHome),
            EnableRaisingEvents = true
        };

        try
        {
            process.Start();
            RegisterProcess(process);

            Task stdoutTask = ReadStdoutLinesAsync(process, stdoutLines, rateLimitsResponse);
            Task stderrTask = ReadStderrAsync(process, stderr);

            await SendCodexRequestsAsync(process, cancellationToken);

            Task timeoutTask = Task.Delay(ProfileTimeout, cancellationToken);
            Task exitTask = process.WaitForExitAsync(cancellationToken);
            Task completed = await Task.WhenAny(rateLimitsResponse.Task, exitTask, timeoutTask);

            if (cancellationToken.IsCancellationRequested)
            {
                KillProcess(process);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (completed == timeoutTask)
            {
                KillProcess(process);
                await WaitForReaderAsync(stderrTask);
                return Unavailable(profile, loginRequired: IndicatesCodexLoginRequired(stderr.ToString()));
            }

            CloseStandardInput(process);

            if (!process.HasExited)
            {
                Task gracefulExit = process.WaitForExitAsync(CancellationToken.None);
                if (await Task.WhenAny(gracefulExit, Task.Delay(ProcessExitGrace)) != gracefulExit)
                {
                    KillProcess(process);
                }
            }

            await WaitForReaderAsync(stdoutTask);
            await WaitForReaderAsync(stderrTask);

            if (stdoutLines.Count == 0)
            {
                Debug.WriteLine(stderr.ToString());
                return Unavailable(profile, loginRequired: IndicatesCodexLoginRequired(stderr.ToString()));
            }

            ProfileUsage usage = ParseCodexProfile(profile, stdoutLines);
            return !usage.IsAvailable && IndicatesCodexLoginRequired(stderr.ToString())
                ? usage with { Plan = "Login Required" }
                : usage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            KillProcess(process);
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            KillProcess(process);
            return Unavailable(profile);
        }
        finally
        {
            UnregisterProcess(process);
        }
    }

    private async Task<ProfileUsage> FetchClaudeProfileAsync(ProfileConfig profile, CancellationToken cancellationToken)
    {
        ProfileUsage usage = await _claudeUsageService.FetchAsync(profile.Home, cancellationToken);
        return usage with
        {
            Label = profile.Label,
            Provider = profile.Provider,
            Home = profile.Home
        };
    }

    internal static ProcessStartInfo CreateCodexAppServerStartInfo(string codexHome)
    {
        string cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        ProcessStartInfo startInfo = new()
        {
            FileName = File.Exists(cmdPath) ? cmdPath : "cmd.exe",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // BOM-less UTF-8 is required: Encoding.UTF8 emits a BOM on the
            // first write, which corrupts the initialize line and leaves the
            // app-server permanently uninitialized ("Not initialized" errors).
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };

        startInfo.ArgumentList.Add("/D");
        startInfo.ArgumentList.Add("/S");
        startInfo.ArgumentList.Add("/C");
        startInfo.ArgumentList.Add("codex -s read-only -a never app-server");
        startInfo.Environment["CODEX_HOME"] = codexHome;
        return startInfo;
    }

    private static async Task SendCodexRequestsAsync(Process process, CancellationToken cancellationToken)
    {
        process.StandardInput.NewLine = "\n";
        await process.StandardInput.WriteLineAsync(
            "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"Fluent AgentBar\",\"version\":\"0.1.0\"}}}"
                .AsMemory(),
            cancellationToken);
        await process.StandardInput.WriteLineAsync(
            "{\"method\":\"initialized\",\"params\":{}}".AsMemory(),
            cancellationToken);
        await process.StandardInput.WriteLineAsync(
            "{\"id\":2,\"method\":\"account/read\",\"params\":{\"refreshToken\":false}}".AsMemory(),
            cancellationToken);
        await process.StandardInput.WriteLineAsync(
            "{\"id\":3,\"method\":\"account/rateLimits/read\"}".AsMemory(),
            cancellationToken);
        await process.StandardInput.FlushAsync(cancellationToken);
    }

    private static async Task ReadStdoutLinesAsync(
        Process process,
        List<string> stdoutLines,
        TaskCompletionSource<bool> rateLimitsResponse)
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            lock (stdoutLines)
            {
                stdoutLines.Add(trimmed);
            }

            if (IsJsonRpcResponseLine(trimmed, 3))
            {
                rateLimitsResponse.TrySetResult(true);
            }
        }
    }

    private static async Task ReadStderrAsync(Process process, StringBuilder stderr)
    {
        string text = await process.StandardError.ReadToEndAsync();
        if (text.Length > 0)
        {
            stderr.Append(text);
        }
    }

    private static async Task WaitForReaderAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
    }

    private static void CloseStandardInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
        }
    }

    private static void EnsureCodexProfileHome(string codexHome)
    {
        Directory.CreateDirectory(codexHome);
        string configPath = Path.Combine(codexHome, "config.toml");
        if (File.Exists(configPath))
        {
            return;
        }

        File.WriteAllText(
            configPath,
            "cli_auth_credentials_store = \"file\"" + Environment.NewLine +
            "service_tier = \"fast\"" + Environment.NewLine);
    }

    internal static ProfileUsage ParseCodexProfile(ProfileConfig profile, IReadOnlyList<string> stdoutLines)
    {
        string email = string.Empty;
        string plan = string.Empty;
        int? remainingPercent = null;
        int? weeklyPercent = null;
        DateTimeOffset? primaryResetAt = null;
        DateTimeOffset? weeklyResetAt = null;
        string primaryQuotaLabel = "5h";
        string weeklyQuotaLabel = "Weekly";
        List<QuotaGroupUsage> quotaGroups = [];
        bool rateLimitError = false;

        foreach (string line in stdoutLines)
        {
            using JsonDocument? document = TryParseJson(line);
            if (document is null)
            {
                continue;
            }

            JsonElement root = document.RootElement;
            int? id = GetTopLevelId(root);
            if (id == 2)
            {
                string? accountEmail = FindString(root, "email");
                string? planType = FindString(root, "planType", "plan_type");
                if (!string.IsNullOrWhiteSpace(accountEmail))
                {
                    email = accountEmail;
                }

                if (!string.IsNullOrWhiteSpace(planType))
                {
                    plan = planType;
                }
            }
            else if (id == 3)
            {
                if (HasTopLevelProperty(root, "error") ||
                    !TryGetProperty(root, "result", out JsonElement result))
                {
                    rateLimitError = true;
                    if (IndicatesCodexLoginRequired(line))
                    {
                        plan = "Login Required";
                    }
                    continue;
                }

                string baseLimitId = string.Empty;
                if (TryGetProperty(result, "rateLimits", out JsonElement rateLimits) &&
                    rateLimits.ValueKind == JsonValueKind.Object)
                {
                    baseLimitId = FindString(rateLimits, "limitId", "limit_id") ?? string.Empty;
                    string? rateLimitPlan = FindString(rateLimits, "planType", "plan_type");
                    if (!string.IsNullOrWhiteSpace(rateLimitPlan))
                    {
                        plan = rateLimitPlan;
                    }

                    QuotaGroupUsage? baseGroup = ParseCodexQuotaGroup(rateLimits, string.Empty);
                    if (baseGroup is not null)
                    {
                        quotaGroups.Add(baseGroup);
                        if (TryGetQuotaWindow(rateLimits, "primary", "5h", out QuotaWindowUsage primary))
                        {
                            remainingPercent = primary.RemainingPercent;
                            primaryResetAt = primary.ResetAt;
                            primaryQuotaLabel = primary.Label;
                        }

                        if (TryGetQuotaWindow(rateLimits, "secondary", "Weekly", out QuotaWindowUsage secondary))
                        {
                            weeklyPercent = secondary.RemainingPercent;
                            weeklyResetAt = secondary.ResetAt;
                            weeklyQuotaLabel = secondary.Label;
                        }
                    }
                }

                if (TryGetProperty(result, "rateLimitsByLimitId", out JsonElement rateLimitsById) &&
                    rateLimitsById.ValueKind == JsonValueKind.Object)
                {
                    HashSet<string> seenLimitIds = new(StringComparer.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(baseLimitId))
                    {
                        seenLimitIds.Add(baseLimitId);
                    }

                    foreach (JsonProperty property in rateLimitsById.EnumerateObject())
                    {
                        JsonElement bucket = property.Value;
                        if (bucket.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        string limitId = FindString(bucket, "limitId", "limit_id") ?? property.Name;
                        if (!seenLimitIds.Add(limitId))
                        {
                            continue;
                        }

                        string limitName = FindString(bucket, "limitName", "limit_name") ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(limitName))
                        {
                            limitName = FormatLimitName(limitId);
                        }

                        QuotaGroupUsage? group = ParseCodexQuotaGroup(bucket, limitName);
                        if (group is not null)
                        {
                            quotaGroups.Add(group);
                        }
                    }
                }
            }
        }

        bool available = !rateLimitError && (remainingPercent.HasValue || weeklyPercent.HasValue);
        return new ProfileUsage(
            profile.Label,
            email,
            plan,
            remainingPercent.GetValueOrDefault(),
            weeklyPercent.GetValueOrDefault(),
            available,
            MockUsageData.CodexAccentColor)
        {
            Provider = profile.Provider,
            Home = profile.Home,
            HasCodexAuth = CodexAccountSwitchService.HasProfileAuth(profile),
            IsActiveCodexAccount = CodexAccountSwitchService.IsActiveProfile(profile),
            PrimaryResetAt = primaryResetAt,
            WeeklyResetAt = weeklyResetAt,
            HasPrimaryQuota = remainingPercent.HasValue,
            HasWeeklyQuota = weeklyPercent.HasValue,
            PrimaryQuotaLabel = primaryQuotaLabel,
            WeeklyQuotaLabel = weeklyQuotaLabel,
            QuotaGroups = quotaGroups
        };
    }

    private static QuotaGroupUsage? ParseCodexQuotaGroup(JsonElement bucket, string name)
    {
        List<QuotaWindowUsage> windows = [];
        if (TryGetQuotaWindow(bucket, "primary", "5h", out QuotaWindowUsage primary))
        {
            windows.Add(primary);
        }

        if (TryGetQuotaWindow(bucket, "secondary", "Weekly", out QuotaWindowUsage secondary))
        {
            windows.Add(secondary);
        }

        return windows.Count == 0 ? null : new QuotaGroupUsage(name, windows);
    }

    private static bool TryGetQuotaWindow(
        JsonElement bucket,
        string propertyName,
        string fallbackLabel,
        out QuotaWindowUsage window)
    {
        if (TryGetProperty(bucket, propertyName, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Object &&
            TryReadRemainingPercent(value) is { } remainingPercent)
        {
            window = new QuotaWindowUsage(
                FormatQuotaWindowLabel(value, fallbackLabel),
                remainingPercent,
                true,
                TryReadResetTime(value),
                MockUsageData.CodexAccentColor);
            return true;
        }

        window = null!;
        return false;
    }

    private static string FormatQuotaWindowLabel(JsonElement window, string fallbackLabel)
    {
        if (!TryFindNumber(window, out double rawMinutes, "windowDurationMins", "window_duration_mins") ||
            rawMinutes <= 0)
        {
            return fallbackLabel;
        }

        int minutes = Math.Max(1, (int)Math.Round(rawMinutes));
        if (minutes == 7 * 24 * 60)
        {
            return "Weekly";
        }

        if (minutes % (24 * 60) == 0)
        {
            return $"{minutes / (24 * 60)}d";
        }

        if (minutes % 60 == 0)
        {
            return $"{minutes / 60}h";
        }

        return $"{minutes}m";
    }

    private static string FormatLimitName(string limitId)
    {
        string[] tokens = limitId
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 0
            ? "Additional usage"
            : string.Join(' ', tokens.Select(token => char.ToUpperInvariant(token[0]) + token[1..]));
    }

    private static DateTimeOffset? TryReadResetTime(JsonElement element)
    {
        if (TryFindNumber(element, out double epoch, "resets_at", "resetsAt") && epoch > 0)
        {
            long value = (long)epoch;
            return value > 10_000_000_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
        }

        if (TryFindNumber(element, out double resetsIn, "resets_in_seconds", "resetsInSeconds") && resetsIn > 0)
        {
            return DateTimeOffset.Now.AddSeconds(resetsIn);
        }

        return null;
    }

    private static JsonDocument? TryParseJson(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsJsonRpcResponseLine(string line, int responseId)
    {
        using JsonDocument? document = TryParseJson(line);
        if (document is null)
        {
            return false;
        }

        JsonElement root = document.RootElement;
        return GetTopLevelId(root) == responseId &&
               (HasTopLevelProperty(root, "result") || HasTopLevelProperty(root, "error"));
    }

    private static int? GetTopLevelId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !TryGetProperty(root, "id", out JsonElement idElement))
        {
            return null;
        }

        if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out int id))
        {
            return id;
        }

        return null;
    }

    private static bool HasTopLevelProperty(JsonElement root, string propertyName)
    {
        return root.ValueKind == JsonValueKind.Object && TryGetProperty(root, propertyName, out _);
    }

    private static string? FindString(JsonElement element, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            if (TryFindProperty(element, propertyName, out JsonElement value) &&
                value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }

        return null;
    }

    private static int? TryReadRemainingPercent(JsonElement element)
    {
        if (TryFindNumber(element, out double usedPercent, "usedPercent", "used_percent", "percentUsed", "percent_used"))
        {
            return ClampPercent(100 - usedPercent);
        }

        if (TryFindNumber(element, out double remainingPercent, "remainingPercent", "remaining_percent"))
        {
            return ClampPercent(remainingPercent);
        }

        return null;
    }

    private static int ClampPercent(double value)
    {
        return (int)Math.Clamp(Math.Round(value), 0, 100);
    }

    private static bool IndicatesCodexLoginRequired(string text)
    {
        return text.Contains("invalid_refresh_token", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("sign in again", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("login required", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("token could not be refreshed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryFindNumber(JsonElement element, out double number, params string[] propertyNames)
    {
        foreach (string propertyName in propertyNames)
        {
            if (TryFindProperty(element, propertyName, out JsonElement value))
            {
                if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number))
                {
                    return true;
                }

                if (value.ValueKind == JsonValueKind.String &&
                    double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    return true;
                }
            }
        }

        number = 0;
        return false;
    }

    private static bool TryFindProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (TryGetProperty(element, propertyName, out value))
            {
                return true;
            }

            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (TryFindProperty(property.Value, propertyName, out value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                if (TryFindProperty(item, propertyName, out value))
                {
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static ProfileUsage Unavailable(ProfileConfig profile)
    {
        return Unavailable(profile, MockUsageData.CodexAccentColor);
    }

    private static ProfileUsage Unavailable(ProfileConfig profile, bool loginRequired)
    {
        return Unavailable(
            profile,
            MockUsageData.CodexAccentColor,
            loginRequired ? "Login Required" : string.Empty);
    }

    private static ProfileUsage Unavailable(
        ProfileConfig profile,
        Windows.UI.Color accentColor,
        string plan = "")
    {
        string email = AppConfigStore.IsProvider(profile, "gemini") ? GeminiProfileSettings.Email(profile) ?? string.Empty : string.Empty;
        return new ProfileUsage(profile.Label, email, plan, 0, 0, false, accentColor)
        {
            Provider = profile.Provider,
            Home = profile.Home,
            HasPrimaryQuota = false,
            HasWeeklyQuota = false,
            HasCodexAuth = AppConfigStore.IsProvider(profile, "codex") &&
                CodexAccountSwitchService.HasProfileAuth(profile),
            IsActiveCodexAccount = AppConfigStore.IsProvider(profile, "codex") &&
                CodexAccountSwitchService.IsActiveProfile(profile)
        };
    }

    private void RegisterProcess(Process process)
    {
        lock (_processLock)
        {
            _activeProcesses.Add(process);
        }
    }

    private void UnregisterProcess(Process process)
    {
        lock (_processLock)
        {
            _activeProcesses.Remove(process);
        }
    }

    private void KillActiveProcesses()
    {
        Process[] processes;
        lock (_processLock)
        {
            processes = [.. _activeProcesses];
        }

        foreach (Process process in processes)
        {
            KillProcess(process);
        }
    }

    private static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_loopLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cts = _loopCts;
            _loopCts = null;
        }

        AppConfigStore.Changed -= OnConfigChanged;
        cts?.Cancel();
        KillActiveProcesses();
        _claudeUsageService.Dispose();
        _geminiUsageService.Dispose();
        _cursorUsageService.Dispose();
        _grokUsageService.Dispose();
        _openCodeGoUsageService.Dispose();
        _pluginUsageService.Dispose();
        _openCodeGoTokenStatsService.Dispose();
        _pricingCatalog.Dispose();
        _fetchLock.Dispose();
        cts?.Dispose();
    }
}
