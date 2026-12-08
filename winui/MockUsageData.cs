using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace FluentAgentBar;

public sealed record ProviderUsage(
    string Name,
    string Badge,
    IReadOnlyList<ProfileUsage> Profiles) : INotifyPropertyChanged
{
    private const double ChartHeight = 64;
    private const double MinBarHeight = 6;

    private bool _isHistoryExpanded;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TokenStats? Tokens { get; init; }
    public IReadOnlyList<DailyTokenStats>? History { get; init; }

    // Mutating this in place (instead of rebuilding the Providers list) is
    // what keeps expand/collapse flicker-free: the repeater never
    // re-templates, so the quota bars do not replay their fill animation.
    public bool IsHistoryExpanded
    {
        get => _isHistoryExpanded;
        set
        {
            if (_isHistoryExpanded == value)
            {
                return;
            }

            _isHistoryExpanded = value;
            foreach (QuotaGroupUsage group in Profiles.SelectMany(profile => profile.QuotaGroups ?? []))
            {
                group.DetailsExpanded = value;
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHistoryExpanded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HistoryVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HistoryChevronGlyph)));
        }
    }
    public string ProfileCountText => Profiles.Count == 1 ? "1 profile" : $"{Profiles.Count} profiles";
    public string TokensText => Tokens?.Summary ?? string.Empty;
    public bool HasTokens => Tokens is not null;
    public Visibility TokensVisibility => HasTokens ? Visibility.Visible : Visibility.Collapsed;
    public Geometry LogoGeometry => ProviderIcons.GeometryFor(Name);
    public Brush LogoBrush => ProviderIcons.BrushFor(Name);

    public bool HasHistory =>
        History is not null &&
        History.Any(day => day.Stats.TotalInputTokens + day.Stats.OutputTokens > 0);

    // Detail rows (plugin sections) fold away with the chart.
    public bool HasCollapsibleDetails =>
        Profiles.Any(profile => profile.QuotaGroups?.Any(group => group.Sections.Count > 0) == true);

    public bool HasExpandableContent => HasHistory || HasCollapsibleDetails;

    public Visibility HistoryToggleVisibility => HasExpandableContent ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HistoryVisibility => HasHistory && IsHistoryExpanded ? Visibility.Visible : Visibility.Collapsed;
    public string HistoryChevronGlyph => IsHistoryExpanded ? "\uE70E" : "\uE70D";

    private Color AccentColor => MockUsageData.AccentColorFor(Name);

    public IReadOnlyList<HistoryBar> HistoryBars
    {
        get
        {
            if (History is null || !HasHistory)
            {
                return [];
            }

            long maxActivity = Math.Max(1, History.Max(day => DayActivity(day.Stats)));
            bool hasCost = History.Any(day => day.Stats.CostUsd > 0.005);
            DateTime today = DateTime.Today;
            List<HistoryBar> bars = [];

            foreach (DailyTokenStats day in History)
            {
                long activity = DayActivity(day.Stats);
                double height = activity == 0
                    ? MinBarHeight
                    : MinBarHeight + ((ChartHeight - MinBarHeight) * activity / maxActivity);
                bool isToday = day.Date == today;

                bars.Add(new HistoryBar(
                    day.Date.ToString("ddd", CultureInfo.CurrentCulture).TrimEnd('.'),
                    ValueLabel(day.Stats, activity, hasCost),
                    $"{day.Date.ToString("ddd d MMM", CultureInfo.CurrentCulture)} · {day.Stats.ShortSummary}",
                    Math.Round(height, 1),
                    CreateBarBrush(),
                    isToday ? 1.0 : 0.45,
                    isToday ? FontWeights.SemiBold : FontWeights.Normal));
            }

            return bars;
        }
    }

    // Days are labeled with the cost when pricing is known (what people
    // actually feel), otherwise with the raw token volume.
    internal static string ValueLabel(TokenStats stats, long activity, bool hasCost)
    {
        if (activity == 0)
        {
            return string.Empty;
        }

        // A day spent only on unpriced models keeps its token volume instead
        // of reading as free.
        if (hasCost && (stats.CostUsd > 0 || stats.UnpricedTokens == 0))
        {
            return FormatBarCost(stats.CostUsd, stats.CurrencySymbol);
        }

        return TokenStats.FormatTokenCount(activity);
    }

    // Cheap models (OpenCode Go) spend cents a day, so small amounts keep two
    // decimals instead of collapsing to "$0.0".
    internal static string FormatBarCost(double cost, string symbol = "$")
    {
        if (cost < 0.005)
        {
            return "<" + symbol + "0.01";
        }

        if (cost < 0.995)
        {
            return symbol + cost.ToString("0.00", CultureInfo.InvariantCulture);
        }

        return cost < 9.95
            ? symbol + cost.ToString("0.0", CultureInfo.InvariantCulture)
            : symbol + Math.Round(cost).ToString(CultureInfo.InvariantCulture);
    }

    // Slim pill with a vertical fade: full accent at the top, softer at the
    // base, so the chart reads light instead of blocky.
    private Brush CreateBarBrush()
    {
        Color accent = AccentColor;
        LinearGradientBrush brush = new()
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        brush.GradientStops.Add(new GradientStop { Color = accent, Offset = 0 });
        brush.GradientStops.Add(new GradientStop
        {
            Color = Color.FromArgb(130, accent.R, accent.G, accent.B),
            Offset = 1
        });
        return brush;
    }

    public string HistorySummaryText
    {
        get
        {
            if (History is null || !HasHistory)
            {
                return string.Empty;
            }

            TokenStats total = new(
                History.Sum(day => day.Stats.InputTokens),
                History.Sum(day => day.Stats.OutputTokens),
                History.Sum(day => day.Stats.CacheReadTokens),
                History.Sum(day => day.Stats.CacheCreationTokens),
                History.Sum(day => day.Stats.CostUsd),
                History.Sum(day => day.Stats.UnpricedTokens),
                History[0].Stats.CurrencySymbol);
            return $"Last {History.Count} days · {total.ShortSummary}";
        }
    }

    private static long DayActivity(TokenStats stats)
    {
        return stats.TotalInputTokens + stats.OutputTokens;
    }
}

public sealed record HistoryBar(
    string DayLabel,
    string ValueText,
    string Tooltip,
    double BarHeight,
    Brush BarBrush,
    double BarOpacity,
    Windows.UI.Text.FontWeight LabelWeight);

public sealed record QuotaWindowUsage(
    string Label,
    int RemainingPercent,
    bool IsAvailable,
    DateTimeOffset? ResetAt,
    Color AccentColor)
{
    public string RemainingText => IsAvailable ? $"{Math.Clamp(RemainingPercent, 0, 100)}%" : "--";
    public Brush AccentBrush => new SolidColorBrush(AccentColor);
}

public sealed record QuotaGroupUsage(
    string Name,
    IReadOnlyList<QuotaWindowUsage> Windows) : INotifyPropertyChanged
{
    private bool _detailsExpanded;

    public event PropertyChangedEventHandler? PropertyChanged;

    // Set by the provider card's expand toggle: detail rows show only when
    // the card is expanded, and a group made only of rows hides entirely.
    public bool DetailsExpanded
    {
        get => _detailsExpanded;
        set
        {
            if (_detailsExpanded == value)
            {
                return;
            }

            _detailsExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SectionsVisibility)));
        }
    }

    // Plugin detail sections folded under this group's bars; they show only
    // while the provider card is expanded (inside the group's StackPanel, so a
    // hidden section leaves no gap).
    public IReadOnlyList<QuotaDetailSection> Sections { get; init; } = [];

    public Visibility SectionsVisibility =>
        Sections.Count > 0 && DetailsExpanded ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NameVisibility => string.IsNullOrWhiteSpace(Name)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string ResetsText
    {
        get
        {
            List<QuotaWindowUsage> resetting = Windows.Where(window => window.ResetAt.HasValue).ToList();
            if (resetting.Count == 0)
            {
                return string.Empty;
            }

            // Windows that all reset together (monthly allowances) read once.
            if (resetting.Count > 1 && resetting.All(window => window.ResetAt == resetting[0].ResetAt))
            {
                return "Resets · " + FormatReset(resetting[0].ResetAt!.Value);
            }

            return "Resets · " + string.Join(" · ", resetting.Select(window => $"{window.Label} {FormatReset(window.ResetAt!.Value)}"));
        }
    }

    public Visibility ResetsVisibility => ResetsText.Length > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string? Note { get; init; }

    public Visibility NoteVisibility => string.IsNullOrWhiteSpace(Note)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public IReadOnlyList<QuotaDetailRow> Rows { get; init; } = [];

    public Visibility RowsVisibility => Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    public Visibility WindowsVisibility => Windows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    private static string FormatReset(DateTimeOffset resetAt) => ResetFormat.Format(resetAt);
}

public sealed record QuotaDetailRow(string Label, string Value);

public sealed record QuotaDetailSection(string Title, IReadOnlyList<QuotaDetailRow> Rows)
{
    public Visibility TitleVisibility => string.IsNullOrWhiteSpace(Title) ? Visibility.Collapsed : Visibility.Visible;
}

// "01:00" for a reset later today, otherwise weekday, day and month
// ("mar 1 déc 01:00") so weekly and monthly resets read unambiguously.
internal static class ResetFormat
{
    internal static string Format(DateTimeOffset resetAt) => Format(resetAt.LocalDateTime, DateTime.Today, CultureInfo.CurrentCulture);

    internal static string Format(DateTime local, DateTime today, CultureInfo culture)
    {
        string time = local.ToString("HH:mm", culture);
        if (local.Date == today)
        {
            return time;
        }

        string weekday = local.ToString("ddd", culture).TrimEnd('.');
        string month = local.ToString("MMM", culture).TrimEnd('.');
        return $"{weekday} {local.Day} {month} {time}";
    }
}

public sealed record ProfileUsage(
    string Label,
    string Email,
    string Plan,
    int RemainingPercent,
    int WeeklyPercent,
    bool IsAvailable,
    Color AccentColor)
{
    public string Provider { get; init; } = "codex";
    public string Home { get; init; } = string.Empty;
    public bool HasCodexAuth { get; init; }
    public bool IsActiveCodexAccount { get; init; }
    public DateTimeOffset? PrimaryResetAt { get; init; }
    public DateTimeOffset? WeeklyResetAt { get; init; }
    public bool HasPrimaryQuota { get; init; } = true;
    public bool HasWeeklyQuota { get; init; } = true;
    public string PrimaryQuotaLabel { get; init; } = "5h";
    public string WeeklyQuotaLabel { get; init; } = "Weekly";
    public IReadOnlyList<QuotaGroupUsage>? QuotaGroups { get; init; }
    // Provider-reported daily usage (plugin costUsage), merged into the
    // provider's history chart.
    public IReadOnlyList<DailyTokenStats>? DailyHistory { get; init; }
    // Provider-specific fix shown instead of the generic unavailable text, e.g. "Run 'agy update'".
    public string StatusHint { get; init; } = string.Empty;

    public string RemainingText => IsAvailable && HasPrimaryQuota
        ? $"{Math.Clamp(RemainingPercent, 0, 100)}%"
        : "--";
    public string WeeklyText => IsAvailable && HasWeeklyQuota
        ? $"{Math.Clamp(WeeklyPercent, 0, 100)}%"
        : "--";
    public string UsageStatusText => IsAvailable
        ? string.Empty
        : StatusHint.Length > 0
            ? StatusHint
            : Plan.Contains("Login Required", StringComparison.OrdinalIgnoreCase)
                ? "Sign in again from Settings to restore usage."
                : "Usage unavailable. Refresh, then sign in again if it persists.";
    public Visibility UsageStatusVisibility => IsAvailable
        ? Visibility.Collapsed
        : Visibility.Visible;
    public Brush AccentBrush => new SolidColorBrush(AccentColor);
    public bool IsCodexProfile => AppConfigStore.NormalizeProvider(Provider) == "codex";
    public bool CanSwitchCodexAccount => IsCodexProfile && HasCodexAuth && !IsActiveCodexAccount;
    public Visibility CodexSwitchVisibility => IsCodexProfile && HasCodexAuth
        ? Visibility.Visible
        : Visibility.Collapsed;
    public string CodexSwitchText => IsActiveCodexAccount ? "Active" : "Switch";
    public string CodexSwitchGlyph => IsActiveCodexAccount ? "\uE73E" : "\uE8AB";
    public string CodexSwitchTooltip => IsActiveCodexAccount
        ? "This Codex account is active"
        : $"Switch Codex to {Label}";

    public IReadOnlyList<QuotaGroupUsage> DisplayQuotaGroups
    {
        get
        {
            if (QuotaGroups is { Count: > 0 })
            {
                return QuotaGroups;
            }

            List<QuotaWindowUsage> windows = [];
            if (HasPrimaryQuota)
            {
                windows.Add(new QuotaWindowUsage(
                    PrimaryQuotaLabel,
                    RemainingPercent,
                    IsAvailable,
                    PrimaryResetAt,
                    AccentColor));
            }

            if (HasWeeklyQuota)
            {
                windows.Add(new QuotaWindowUsage(
                    WeeklyQuotaLabel,
                    WeeklyPercent,
                    IsAvailable,
                    WeeklyResetAt,
                    AccentColor));
            }

            return [new QuotaGroupUsage(string.Empty, windows)];
        }
    }

    public string ResetsText
    {
        get
        {
            List<string> parts = [];
            if (PrimaryResetAt is { } primary)
            {
                parts.Add($"5h {FormatReset(primary)}");
            }

            if (WeeklyResetAt is { } weekly)
            {
                parts.Add($"Wk {FormatReset(weekly)}");
            }

            return parts.Count == 0 ? string.Empty : "Resets · " + string.Join(" · ", parts);
        }
    }

    public Visibility ResetsVisibility => ResetsText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private static string FormatReset(DateTimeOffset resetAt) => ResetFormat.Format(resetAt);

    // Raw plan identifiers come back as "max", "plus", "max_20x", …
    public string PlanDisplay
    {
        get
        {
            string[] tokens = Plan
                .Replace('_', ' ')
                .Replace('-', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(' ', tokens.Select(token => char.ToUpperInvariant(token[0]) + token[1..]));
        }
    }

    // The account email stays private: only plan + a redacted hint are shown.
    public string DetailText
    {
        get
        {
            string redacted = RedactEmail(Email);
            string plan = PlanDisplay;
            if (plan.Length > 0 && redacted.Length > 0)
            {
                return $"{plan} · {redacted}";
            }

            return plan.Length > 0 ? plan : redacted;
        }
    }

    private static string RedactEmail(string email)
    {
        int at = email.IndexOf('@');
        if (at <= 0)
        {
            return string.Empty;
        }

        return $"{email[0]}•••{email[at..]}";
    }
}

internal static class MockUsageData
{
    internal static readonly Color CodexAccentColor = ParseHexColor("#60CDFF");
    internal static readonly Color ClaudeAccentColor = ParseHexColor("#E08A5E");
    // Calm, desaturated brand-adjacent tints (see docs/design/fluent-windows.md).
    internal static readonly Color GeminiAccentColor = ParseHexColor("#7FA8F8");
    internal static readonly Color CursorAccentColor = ParseHexColor("#9AA3B2");
    internal static readonly Color GrokAccentColor = ParseHexColor("#B4B4B4");
    internal static readonly Color OpenCodeGoAccentColor = ParseHexColor("#A8A39E");

    // Neutral tint for plugin providers without a brand colour.
    internal static readonly Color PluginAccentColor = ParseHexColor("#A0A6B0");

    internal static Color AccentColorFor(string? providerName)
    {
        string normalized = AppConfigStore.NormalizeProvider(providerName);
        if (normalized.StartsWith(PluginCatalog.IdPrefix, StringComparison.Ordinal))
        {
            return PluginCatalog.Find(normalized)?.Color is string brand
                ? CalmTint(ParseHexColor(brand))
                : PluginAccentColor;
        }

        return normalized switch
        {
            "claude" => ClaudeAccentColor,
            "gemini" => GeminiAccentColor,
            "cursor" => CursorAccentColor,
            "grok" => GrokAccentColor,
            "opencodego" => OpenCodeGoAccentColor,
            _ => CodexAccentColor
        };
    }

    internal static string AccentHexFor(string? providerName)
    {
        Color color = AccentColorFor(providerName);
        return $"#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    // Plugin brand colours range from near-black to white and neon; keep the
    // hue but bring saturation and lightness into the calm band the native
    // provider tints use, so bars read on both Mica themes.
    internal static Color CalmTint(Color brand)
    {
        double r = brand.R / 255.0, g = brand.G / 255.0, b = brand.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double lightness = (max + min) / 2;
        double delta = max - min;
        double saturation = delta == 0 ? 0 : delta / (1 - Math.Abs((2 * lightness) - 1));
        double hue = delta == 0 ? 0
            : max == r ? 60 * (((g - b) / delta) % 6)
            : max == g ? 60 * (((b - r) / delta) + 2)
            : 60 * (((r - g) / delta) + 4);
        if (hue < 0)
        {
            hue += 360;
        }

        saturation = Math.Min(saturation, 0.62) * 0.85;
        lightness = Math.Clamp(lightness, 0.58, 0.72);
        double chroma = (1 - Math.Abs((2 * lightness) - 1)) * saturation;
        double x = chroma * (1 - Math.Abs(((hue / 60) % 2) - 1));
        double m = lightness - (chroma / 2);
        (double r1, double g1, double b1) = hue switch
        {
            < 60 => (chroma, x, 0d),
            < 120 => (x, chroma, 0d),
            < 180 => (0d, chroma, x),
            < 240 => (0d, x, chroma),
            < 300 => (x, 0d, chroma),
            _ => (chroma, 0d, x)
        };
        return Color.FromArgb(
            255,
            (byte)Math.Round((r1 + m) * 255),
            (byte)Math.Round((g1 + m) * 255),
            (byte)Math.Round((b1 + m) * 255));
    }

    public static ProfileUsage PrimaryProfile => CreatePrimaryProfile(AppConfigStore.Load());

    public static ProfileUsage CreatePrimaryProfile(AppConfig config)
    {
        ProfileConfig profile = config.Profiles.FirstOrDefault(profile =>
                AppConfigStore.IsProvider(profile, "codex") && profile.Enabled)
            ?? config.Profiles.FirstOrDefault(profile => AppConfigStore.IsProvider(profile, "codex"))
            ?? config.Profiles.First();
        return new ProfileUsage(profile.Label, string.Empty, "Pro", 72, 54, true, CodexAccentColor)
        {
            Provider = profile.Provider,
            Home = profile.Home,
            HasCodexAuth = CodexAccountSwitchService.HasProfileAuth(profile),
            IsActiveCodexAccount = CodexAccountSwitchService.IsActiveProfile(profile)
        };
    }

    public static ProfileUsage CreateUnavailableProfile(ProfileConfig profile)
    {
        string email = AppConfigStore.IsProvider(profile, "gemini") ? GeminiProfileSettings.Email(profile) ?? string.Empty : string.Empty;
        return new ProfileUsage(profile.Label, email, string.Empty, 0, 0, false, AccentColorFor(profile.Provider))
        {
            Provider = profile.Provider,
            Home = profile.Home,
            HasPrimaryQuota = false,
            HasWeeklyQuota = false,
            HasCodexAuth = CodexAccountSwitchService.HasProfileAuth(profile),
            IsActiveCodexAccount = CodexAccountSwitchService.IsActiveProfile(profile)
        };
    }

    public static IReadOnlyList<ProviderUsage> CreateProviders(AppConfig config)
    {
        List<ProfileUsage> geminiProfiles = config.Profiles
            .Where(profile => AppConfigStore.IsProvider(profile, "gemini") && profile.Enabled)
            .Select(CreateUnavailableProfile)
            .ToList();
        List<ProfileUsage> codexProfiles = config.Profiles
            .Where(profile => AppConfigStore.IsProvider(profile, "codex") && profile.Enabled)
            .Select((profile, index) => new ProfileUsage(
                profile.Label,
                string.Empty,
                index == 0 ? "Pro" : "Team",
                index == 0 ? 72 : 43,
                index == 0 ? 54 : 61,
                true,
                CodexAccentColor)
            {
                Provider = profile.Provider,
                Home = profile.Home,
                HasCodexAuth = CodexAccountSwitchService.HasProfileAuth(profile),
                IsActiveCodexAccount = CodexAccountSwitchService.IsActiveProfile(profile)
            })
            .ToList();
        if (codexProfiles.Count == 0 && geminiProfiles.Count == 0)
        {
            codexProfiles.Add(CreatePrimaryProfile(config));
        }

        List<ProviderUsage> providers = [];
        if (codexProfiles.Count > 0)
        {
            providers.Add(new ProviderUsage("Codex", "C", codexProfiles));
        }

        List<ProfileUsage> claudeProfiles = config.Profiles
            .Where(profile => AppConfigStore.IsProvider(profile, "claude") && profile.Enabled)
            .Select(profile => new ProfileUsage("Personal", string.Empty, "Pro", 88, 76, true, ClaudeAccentColor) with
            {
                Label = profile.Label,
                Provider = profile.Provider,
                Home = profile.Home
            })
            .ToList();

        if (claudeProfiles.Count > 0)
        {
            providers.Add(new ProviderUsage("Claude", "A", claudeProfiles));
        }

        if (geminiProfiles.Count > 0)
        {
            providers.Add(new ProviderUsage("Gemini", "G", geminiProfiles));
        }

        return providers;
    }

    public static IReadOnlyList<ProviderUsage> CreateProviders()
    {
        AppConfig config = AppConfigStore.Load();
        return CreateProviders(config);
    }

    private static Color ParseHexColor(string value)
    {
        string hex = value.TrimStart('#');
        byte r = Convert.ToByte(hex[..2], 16);
        byte g = Convert.ToByte(hex.Substring(2, 2), 16);
        byte b = Convert.ToByte(hex.Substring(4, 2), 16);
        return Color.FromArgb(255, r, g, b);
    }
}
