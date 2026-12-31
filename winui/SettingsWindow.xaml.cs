using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml.Controls.Primitives;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;
using Windows.Graphics;
using Windows.UI.ViewManagement;

namespace FluentAgentBar;

public sealed partial class SettingsWindow : Window
{
    private const int WindowLogicalWidth = 920;
    private const int WindowLogicalHeight = 680;
    private const double ContentSideMargin = 40;
    private const double MinimumContentWidth = 520;

    // Provider tiles in the "New profile" dialog wrap after this many per row;
    // 3 x 96 + 2 x 8 spacing fits the 320px dialog content width.
    private const int ProviderTilesPerRow = 3;
    private const double ProviderTileMinWidth = 96;

    private static SettingsWindow? _instance;

    private readonly IntPtr _hwnd;
    private readonly AppWindow _appWindow;
    private bool _isApplyingConfig;

    public SettingsWindow()
    {
        InitializeComponent();

        ContentPanel.Loaded += OnContentPanelLoaded;
        SettingsScroll.SizeChanged += OnSettingsScrollSizeChanged;

        Title = "Fluent AgentBar Settings";
        SystemBackdrop = new MicaBackdrop();

        _hwnd = WindowNative.GetWindowHandle(this);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        NativeMethods.SetImmersiveDarkMode(_hwnd, ShouldUseDarkTitleBar());
        ConfigureWindow();
        ApplyConfig(AppConfigStore.Load());
        AppConfigStore.Changed += OnConfigChanged;
        WindowsStartupService.Changed += OnStartupChanged;
        Closed += OnClosed;
    }

    private void OnContentPanelLoaded(object sender, RoutedEventArgs e)
    {
        UpdateContentPanelWidth();
    }

    private void OnSettingsScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateContentPanelWidth();
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() => ApplyConfig(AppConfigStore.Load()));
    }

    private void OnStartupChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyStartupState);
    }

    private void ApplyConfig(AppConfig config)
    {
        _isApplyingConfig = true;
        try
        {
            RefreshIntervalNumberBox.Value = Math.Clamp(config.RefreshIntervalSeconds, 30, 3600);
            StartupToggle.IsOn = WindowsStartupService.IsEnabled();
            WidgetGlowToggle.IsOn = config.WidgetGlowEnabled;
            BackdropComboBox.SelectedIndex =
                string.Equals(config.FlyoutStyle, "solid", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        }
        finally
        {
            _isApplyingConfig = false;
        }

        RebuildProfileCards(config);
    }

    private void ApplyStartupState()
    {
        _isApplyingConfig = true;
        try
        {
            StartupToggle.IsOn = WindowsStartupService.IsEnabled();
        }
        finally
        {
            _isApplyingConfig = false;
        }
    }

    private void RebuildProfileCards(AppConfig config)
    {
        ProfilesPanel.Children.Clear();
        for (int i = 0; i < config.Profiles.Count; i++)
        {
            ProfilesPanel.Children.Add(CreateProfileCard(config, i));
        }
    }

    private CommunityToolkit.WinUI.Controls.SettingsCard CreateProfileCard(AppConfig config, int profileIndex)
    {
        ProfileConfig profile = config.Profiles[profileIndex];
        bool canRemove = config.Profiles.Count > 1;

        ToggleSwitch enabledToggle = new()
        {
            IsOn = profile.Enabled,
            OffContent = "",
            OnContent = ""
        };
        ToolTipService.SetToolTip(enabledToggle, "Enabled");
        enabledToggle.Toggled += (_, _) =>
        {
            if (_isApplyingConfig)
            {
                return;
            }

            AppConfig current = AppConfigStore.Load();
            if (profileIndex < current.Profiles.Count &&
                current.Profiles[profileIndex].Enabled != enabledToggle.IsOn)
            {
                current.Profiles[profileIndex].Enabled = enabledToggle.IsOn;
                AppConfigStore.Save(current);
            }
        };

        bool usesApiKey = AppConfigStore.IsProvider(profile, "opencodego");
        bool isPlugin = AppConfigStore.IsPluginProvider(profile.Provider);
        bool isGemini = AppConfigStore.IsProvider(profile, "gemini");
        Button loginButton = new()
        {
            MinWidth = 72,
            Content = isPlugin ? "Setup" : usesApiKey ? "API key" : "Login"
        };
        loginButton.Click += async (_, _) => await StartProfileLoginAsync(profileIndex);

        Button editButton = new() { MinWidth = 80, Content = isGemini ? "Edit" : "Rename" };
        editButton.Click += async (_, _) => await (isGemini ? EditGeminiProfileAsync(profileIndex) : RenameProfileAsync(profileIndex));

        Button removeButton = new()
        {
            Content = new FontIcon { FontSize = 14, Glyph = "" },
            IsEnabled = canRemove
        };
        ToolTipService.SetToolTip(removeButton, canRemove ? "Remove profile" : "The last profile cannot be removed");
        removeButton.Click += async (_, _) => await RemoveProfileAsync(profileIndex);

        StackPanel actions = new()
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        actions.Children.Add(enabledToggle);
        actions.Children.Add(loginButton);
        actions.Children.Add(editButton);
        actions.Children.Add(removeButton);

        string providerName = AppConfigStore.DisplayNameFor(profile.Provider);
        return new CommunityToolkit.WinUI.Controls.SettingsCard
        {
            Header = profile.Label,
            Description = isPlugin
                ? $"{providerName} · {PluginCredentialsSummary(profile)}"
                : isGemini
                    ? $"{providerName} · {GeminiProfileSettings.Email(profile) ?? "Follows the active sign-in"}"
                : usesApiKey
                    ? $"{providerName} · {(OpenCodeGoUsageService.ReadApiKey(profile.Home) is null ? "No API key" : "API key saved")}"
                    : $"{providerName} · {AppConfigStore.ProfilePathLabel(profile.Home)}",
            HeaderIcon = new PathIcon
            {
                Data = ProviderIcons.IconGeometryFor(providerName, 16),
                Foreground = ProviderIcons.BrushForTheme(providerName, Root.ActualTheme)
            },
            Content = actions
        };
    }

    private async void OnAddProfileClick(object sender, RoutedEventArgs e)
    {
        (string provider, string label, string apiKey)? choice = await PromptForNewProfileAsync();
        if (choice is not { } newProfile)
        {
            return;
        }

        if (newProfile.provider == "gemini")
        {
            await AddGeminiAccountAsync();
            return;
        }

        AppConfig config = AppConfigStore.Load();
        if (config.Profiles.Any(profile =>
                AppConfigStore.IsProvider(profile, newProfile.provider) &&
                string.Equals(profile.Label, newProfile.label, StringComparison.OrdinalIgnoreCase)))
        {
            await ShowMessageAsync(
                "Profile exists",
                $"A {AppConfigStore.DisplayNameFor(newProfile.provider)} profile named \"{newProfile.label}\" already exists.");
            return;
        }

        string home = AppConfigStore.DefaultHomeForLabel(newProfile.provider, newProfile.label);
        try
        {
            Directory.CreateDirectory(Environment.ExpandEnvironmentVariables(home));
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not create profile folder", ex.Message);
            return;
        }

        // Saved before the profile so the first refresh already finds the key.
        if (string.Equals(newProfile.provider, "opencodego", StringComparison.Ordinal) &&
            !await TrySaveOpenCodeGoKeyAsync(home, newProfile.apiKey))
        {
            return;
        }

        config.Profiles.Add(new ProfileConfig
        {
            Provider = newProfile.provider,
            Label = newProfile.label,
            Home = home,
            Enabled = true
        });
        AppConfigStore.Save(config);

        // Plugin providers need their key or cookie before the first refresh.
        if (AppConfigStore.IsPluginProvider(newProfile.provider))
        {
            await EditPluginCredentialsAsync(config.Profiles.Count - 1);
        }
    }

    private static string PluginCredentialsSummary(ProfileConfig profile)
    {
        PluginCatalogEntry? entry = PluginCatalog.Find(profile.Provider);
        if (entry is null)
        {
            return "Unknown provider";
        }

        bool hasSecrets = PluginUsageService.ReadSecrets(entry.Id, profile.Home).Count > 0;
        bool hasSettings = profile.Settings is { Count: > 0 };
        return hasSecrets || hasSettings
            ? entry.UsesCookies ? "Cookie saved" : "Credentials saved"
            : entry.UsesCookies ? "No cookie" : "No credentials";
    }

    private async Task<(string provider, string label, string apiKey)?> PromptForNewProfileAsync()
    {
        AppConfig config = AppConfigStore.Load();
        Dictionary<string, ToggleButton> tilesByProvider = new(StringComparer.Ordinal);
        string selectedProvider = "codex";
        // Assigned once the dialog exists; tile clicks only happen after that.
        Action updatePrimaryButton = () => { };

        TextBlock toolHomeHint = new()
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Visibility = Visibility.Collapsed
        };

        PasswordBox apiKeyBox = new()
        {
            PlaceholderText = "OpenCode Go API key",
            MinWidth = 280,
            Visibility = Visibility.Collapsed
        };

        TextBox nameBox = new()
        {
            PlaceholderText = "Profile name",
            MinWidth = 280
        };

        bool IsGeminiSelected() => selectedProvider == "gemini";

        void UpdateToolHomeHint()
        {
            bool usesApiKey = string.Equals(selectedProvider, "opencodego", StringComparison.Ordinal);
            apiKeyBox.Visibility = usesApiKey ? Visibility.Visible : Visibility.Collapsed;
            nameBox.Visibility = IsGeminiSelected() ? Visibility.Collapsed : Visibility.Visible;
            if (IsGeminiSelected())
            {
                toolHomeHint.Text = "Import a detected Google account or sign in with another one.";
                toolHomeHint.Visibility = Visibility.Visible;
            }
            else if (usesApiKey)
            {
                toolHomeHint.Text =
                    "Paste the API key from opencode.ai/console/go. It is checked once, then kept in " +
                    "Windows Credential Manager. Token history comes from the local opencode data.";
                toolHomeHint.Visibility = Visibility.Visible;
            }
            else if (PluginCatalog.Find(selectedProvider) is { } plugin &&
                AppConfigStore.IsPluginProvider(selectedProvider))
            {
                toolHomeHint.Text = plugin.UsesCookies
                    ? $"{plugin.Name} reads your signed-in web session: after adding, paste its Cookie header " +
                      "from the browser's developer tools. It is kept in Windows Credential Manager."
                    : $"After adding, enter the {plugin.Name} API key. It is kept in Windows Credential Manager.";
                toolHomeHint.Visibility = Visibility.Visible;
            }
            else if (AppConfigStore.DefaultToolHomeFor(selectedProvider) is string toolHome)
            {
                toolHomeHint.Text =
                    $"{AppConfigStore.DisplayNameFor(selectedProvider)} reads its own tool folder " +
                    $"({AppConfigStore.ProfilePathLabel(toolHome)}); the name is only a label in this list.";
                toolHomeHint.Visibility = Visibility.Visible;
            }
            else
            {
                toolHomeHint.Visibility = Visibility.Collapsed;
            }
        }

        // Radio-style behavior: exactly one tile stays selected.
        StackPanel tiles = new()
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing = 8
        };
        StackPanel? tileRow = null;
        for (int index = 0; index < AppConfigStore.KnownProviders.Count; index++)
        {
            if (index % ProviderTilesPerRow == 0)
            {
                tileRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 8
                };
                tiles.Children.Add(tileRow);
            }

            string provider = AppConfigStore.KnownProviders[index];
            ToggleButton tile = CreateProviderTile(AppConfigStore.DisplayNameFor(provider));
            tile.IsChecked = string.Equals(provider, selectedProvider, StringComparison.Ordinal);

            // Providers backed by an external tool folder hold a single login,
            // so a second profile would only duplicate the same numbers.
            if (provider != "gemini" && AppConfigStore.DefaultToolHomeFor(provider) is not null &&
                config.Profiles.Any(existing => AppConfigStore.IsProvider(existing, provider)))
            {
                tile.IsEnabled = false;
                ToolTipService.SetToolTip(
                    tile,
                    $"{AppConfigStore.DisplayNameFor(provider)} already has a profile; it reads a single tool folder.");
            }

            tile.Click += (_, _) =>
            {
                selectedProvider = provider;
                foreach ((string key, ToggleButton other) in tilesByProvider)
                {
                    other.IsChecked = string.Equals(key, selectedProvider, StringComparison.Ordinal);
                }

                UpdateToolHomeHint();
                updatePrimaryButton();
            };
            tilesByProvider[provider] = tile;
            tileRow!.Children.Add(tile);
        }

        // CodexBar plugin providers do not fit as tiles; they sit in one
        // list whose selection replaces the tile choice.
        List<PluginCatalogEntry> plugins = PluginCatalog.Entries
            .OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        ComboBox pluginBox = new()
        {
            PlaceholderText = $"More providers ({plugins.Count})",
            MinWidth = 280,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = plugins.Select(entry => entry.UsesCookies ? $"{entry.Name} (browser cookie)" : entry.Name).ToList()
        };
        pluginBox.SelectionChanged += (_, _) =>
        {
            if (pluginBox.SelectedIndex < 0)
            {
                return;
            }

            selectedProvider = PluginCatalog.ProviderIdFor(plugins[pluginBox.SelectedIndex]);
            foreach (ToggleButton other in tilesByProvider.Values)
            {
                other.IsChecked = false;
            }

            UpdateToolHomeHint();
            updatePrimaryButton();
        };
        foreach (ToggleButton tile in tilesByProvider.Values)
        {
            tile.Click += (_, _) => pluginBox.SelectedIndex = -1;
        }

        StackPanel content = new() { Spacing = 16, MinWidth = 320 };
        content.Children.Add(tiles);
        content.Children.Add(pluginBox);
        content.Children.Add(nameBox);
        content.Children.Add(apiKeyBox);
        content.Children.Add(toolHomeHint);
        UpdateToolHomeHint();

        ContentDialog dialog = new()
        {
            Title = "New profile",
            Content = content,
            PrimaryButtonText = "Add",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = Root.XamlRoot
        };

        updatePrimaryButton = () =>
        {
            dialog.PrimaryButtonText = IsGeminiSelected() ? "Continue" : "Add";
            dialog.IsPrimaryButtonEnabled = IsGeminiSelected() || (!string.IsNullOrWhiteSpace(nameBox.Text) &&
                (apiKeyBox.Visibility != Visibility.Visible || !string.IsNullOrWhiteSpace(apiKeyBox.Password)));
        };

        nameBox.TextChanged += (_, _) => updatePrimaryButton();
        apiKeyBox.PasswordChanged += (_, _) => updatePrimaryButton();
        dialog.Opened += (_, _) => nameBox.Focus(FocusState.Programmatic);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary ||
            (!IsGeminiSelected() && string.IsNullOrWhiteSpace(nameBox.Text)))
        {
            return null;
        }

        return (selectedProvider, nameBox.Text.Trim(), apiKeyBox.Password.Trim());
    }

    private ToggleButton CreateProviderTile(string providerName)
    {
        Viewbox logo = new()
        {
            Width = 28,
            Height = 28,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new XamlPath
            {
                Data = ProviderIcons.GeometryFor(providerName),
                Fill = ProviderIcons.BrushForTheme(providerName, Root.ActualTheme)
            }
        };

        StackPanel tileContent = new()
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        tileContent.Children.Add(logo);
        tileContent.Children.Add(new TextBlock
        {
            Text = providerName,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        return new ToggleButton
        {
            Content = tileContent,
            MinWidth = ProviderTileMinWidth,
            Padding = new Thickness(12, 14, 12, 12)
        };
    }

    private async Task RenameProfileAsync(int profileIndex)
    {
        AppConfig config = AppConfigStore.Load();
        if (profileIndex >= config.Profiles.Count)
        {
            return;
        }

        ProfileConfig profile = config.Profiles[profileIndex];
        string currentName = profile.Label;
        string? newName = await PromptForProfileNameAsync("Rename profile", currentName, "Rename");
        if (!string.IsNullOrWhiteSpace(newName) && newName.Trim() != currentName)
        {
            profile.Label = newName.Trim();
            AppConfigStore.Save(config);
        }
    }

    private async Task RemoveProfileAsync(int profileIndex)
    {
        AppConfig config = AppConfigStore.Load();
        if (profileIndex >= config.Profiles.Count || config.Profiles.Count <= 1)
        {
            return;
        }

        ProfileConfig profile = config.Profiles[profileIndex];
        ContentDialog dialog = new()
        {
            Title = "Remove profile",
            Content = AppConfigStore.IsProvider(profile, "gemini")
                ? $"Remove \"{profile.Label}\" from the list? Its saved Google sign-in stays on disk."
                : $"Remove \"{profile.Label}\" from the list? Its profile folder and login stay on disk.",
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Root.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            config.Profiles.RemoveAt(profileIndex);
            AppConfigStore.Save(config);
            if (AppConfigStore.IsProvider(profile, "opencodego"))
            {
                OpenCodeGoUsageService.DeleteApiKey(profile.Home);
            }
            else if (PluginCatalog.Find(profile.Provider) is { } plugin && AppConfigStore.IsPluginProvider(profile.Provider))
            {
                PluginUsageService.DeleteSecrets(plugin.Id, profile.Home);
            }
        }
    }

    private async Task StartProfileLoginAsync(int profileIndex)
    {
        AppConfig config = AppConfigStore.Load();
        if (profileIndex >= config.Profiles.Count)
        {
            return;
        }

        ProfileConfig profile = config.Profiles[profileIndex];
        string providerName = AppConfigStore.DisplayNameFor(profile.Provider);
        if (AppConfigStore.IsPluginProvider(profile.Provider))
        {
            await EditPluginCredentialsAsync(profileIndex);
            return;
        }

        if (AppConfigStore.IsProvider(profile, "opencodego"))
        {
            string? apiKey = await PromptForApiKeyAsync($"{providerName} API key · {profile.Label}");
            if (!string.IsNullOrWhiteSpace(apiKey) && await TrySaveOpenCodeGoKeyAsync(profile.Home, apiKey))
            {
                // Re-saving the unchanged config refreshes usage and the cards.
                AppConfigStore.Save(AppConfigStore.Load());
            }

            return;
        }

        if (AppConfigStore.IsProvider(profile, "gemini") &&
            (GeminiProfileSettings.Email(profile) is not null || GeminiUsageService.ResolveAntigravityBinary() is not null))
        {
            await AddGeminiAccountAsync(profile);
            return;
        }

        if (!ProfileLoginService.StartLogin(profile, out string errorMessage))
        {
            await ShowMessageAsync($"Could not start {providerName} login", errorMessage);
            return;
        }

        (string title, string message) = AppConfigStore.NormalizeProvider(profile.Provider) switch
        {
            "claude" => ($"{providerName} login started",
                $"A console window should open to sign in profile \"{profile.Label}\". Refresh usage afterwards."),
            "gemini" => ($"{providerName} login started",
                "A console window should open running the Gemini CLI; it asks you to sign in on first run. " +
                "Refresh usage afterwards."),
            "cursor" => ($"{providerName} login started",
                "If the cursor-agent CLI is installed, a console window opened running \"cursor-agent login\"; " +
                "otherwise the Cursor dashboard opened in your browser and you sign in inside the Cursor app. " +
                "Refresh usage afterwards."),
            "grok" => ($"{providerName} login started",
                "A console window should open running \"grok login\". Refresh usage afterwards."),
            _ => ($"{providerName} login started",
                $"A browser window should open to sign in profile \"{profile.Label}\". Refresh usage afterwards.")
        };
        await ShowMessageAsync(title, message);
    }

    private async Task<string?> PromptForProfileNameAsync(string title, string initialText, string primaryButtonText)
    {
        TextBox nameBox = new()
        {
            Text = initialText,
            PlaceholderText = "Profile name",
            MinWidth = 280
        };

        ContentDialog dialog = new()
        {
            Title = title,
            Content = nameBox,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(initialText),
            XamlRoot = Root.XamlRoot
        };

        nameBox.TextChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);
        };
        dialog.Opened += (_, _) =>
        {
            nameBox.Focus(FocusState.Programmatic);
            nameBox.SelectAll();
        };

        ContentDialogResult result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? nameBox.Text : null;
    }

    // One field per setting the plugin declares (secure ones masked), plus a
    // Cookie header field for cookie-based providers. Secrets go to the
    // Credential Manager, plain values to the profile config; blank secure
    // fields keep what is already saved. The credentials are tried once and
    // the outcome is reported, but saved either way so an offline machine can
    // be set up.
    private async Task EditPluginCredentialsAsync(int profileIndex)
    {
        AppConfig config = AppConfigStore.Load();
        if (profileIndex >= config.Profiles.Count ||
            PluginCatalog.Find(config.Profiles[profileIndex].Provider) is not { } entry)
        {
            return;
        }

        ProfileConfig profile = config.Profiles[profileIndex];
        PluginDefinition definition;
        try
        {
            definition = PluginCatalog.DefinitionFor(entry);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync($"{entry.Name} is unavailable", ex.Message);
            return;
        }

        IReadOnlyDictionary<string, string> savedSecrets = PluginUsageService.ReadSecrets(entry.Id, profile.Home);
        Dictionary<string, string> savedSettings = profile.Settings ?? [];
        Brush secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        Style caption = (Style)Application.Current.Resources["CaptionTextBlockStyle"];

        StackPanel content = new() { Spacing = 12, MinWidth = 340 };
        List<(string Key, bool Secure, Func<string> Read)> fields = [];

        if (entry.UsesCookies)
        {
            string domains = string.Join(", ", definition.CookieDomains);
            content.Children.Add(new TextBlock
            {
                Text = $"Sign in to {domains} in your browser, open the developer tools (F12) → Network, " +
                    "select a request to the site and copy its Cookie request header (or the whole request as cURL).",
                TextWrapping = TextWrapping.Wrap,
                Style = caption,
                Foreground = secondary
            });
            PasswordBox cookieBox = new()
            {
                Header = "Cookie header",
                PlaceholderText = savedSecrets.ContainsKey(PluginUsageService.CookieHeaderKey)
                    ? "Saved · paste to replace"
                    : "name=value; other=value"
            };
            content.Children.Add(cookieBox);
            fields.Add((PluginUsageService.CookieHeaderKey, true, () => cookieBox.Password));
        }

        foreach (PluginSettingDefinition setting in definition.Settings
                     .Where(setting => !PluginDefinition.HostFilledSettings.Contains(setting.Key)))
        {
            if (setting.Secure)
            {
                PasswordBox box = new()
                {
                    Header = setting.Title,
                    PlaceholderText = savedSecrets.ContainsKey(setting.Key) ? "Saved · type to replace" : setting.Subtitle ?? string.Empty
                };
                content.Children.Add(box);
                fields.Add((setting.Key, true, () => box.Password));
            }
            else
            {
                TextBox box = new()
                {
                    Header = setting.Title,
                    PlaceholderText = entry.SettingDefaults?.TryGetValue(setting.Key, out string? fallback) == true
                        ? fallback
                        : setting.Subtitle ?? "Optional",
                    Text = savedSettings.TryGetValue(setting.Key, out string? value) ? value : string.Empty
                };
                content.Children.Add(box);
                fields.Add((setting.Key, false, () => box.Text));
            }
        }

        if (entry.DashboardUrl is string dashboard && Uri.TryCreate(dashboard, UriKind.Absolute, out Uri? dashboardUri))
        {
            content.Children.Add(new HyperlinkButton
            {
                Content = $"Open the {entry.Name} dashboard",
                NavigateUri = dashboardUri,
                Padding = new Thickness(0)
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = "Provider support comes from CodexBar (MIT). Secrets stay in Windows Credential Manager.",
            TextWrapping = TextWrapping.Wrap,
            Style = caption,
            Foreground = secondary
        });

        ContentDialog dialog = new()
        {
            Title = $"{entry.Name} · {profile.Label}",
            Content = new ScrollViewer { Content = content, MaxHeight = 420 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        Dictionary<string, string> secrets = new(savedSecrets, StringComparer.Ordinal);
        Dictionary<string, string> settings = new(StringComparer.Ordinal);
        foreach ((string key, bool secure, Func<string> read) in fields)
        {
            string value = read().Trim();
            if (secure)
            {
                if (value.Length > 0)
                {
                    secrets[key] = value;
                }
            }
            else if (value.Length > 0)
            {
                settings[key] = value;
            }
        }

        if (!PluginUsageService.SaveSecrets(entry.Id, profile.Home, secrets))
        {
            await ShowMessageAsync("Could not save credentials", "Windows Credential Manager refused to store them.");
            return;
        }

        AppConfig latest = AppConfigStore.Load();
        if (profileIndex < latest.Profiles.Count && latest.Profiles[profileIndex].Home == profile.Home)
        {
            latest.Profiles[profileIndex].Settings = settings.Count > 0 ? settings : null;
            AppConfigStore.Save(latest);
        }

        string outcome;
        try
        {
            using PluginUsageService service = new();
            await service.FetchWithInputsAsync(entry, settings, secrets, new FilePluginStorage(entry.Id, profile.Home), CancellationToken.None);
            outcome = $"{entry.Name} answered; usage shows on the next refresh.";
        }
        catch (Exception ex) when (ex is ProviderLoginRequiredException or ProviderStatusException)
        {
            outcome = $"Saved, but {entry.Name} reported: {ex.Message}";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"{entry.Id} credential check failed: {ex.GetType().Name}");
            outcome = $"Saved. {entry.Name} could not be reached to check it ({ex.GetType().Name}).";
        }

        await ShowMessageAsync($"{entry.Name} credentials", outcome);
    }

    private async Task<string?> PromptForApiKeyAsync(string title)
    {
        PasswordBox apiKeyBox = new()
        {
            PlaceholderText = "API key",
            MinWidth = 280
        };

        ContentDialog dialog = new()
        {
            Title = title,
            Content = apiKeyBox,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = Root.XamlRoot
        };

        apiKeyBox.PasswordChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(apiKeyBox.Password);
        };
        dialog.Opened += (_, _) => apiKeyBox.Focus(FocusState.Programmatic);

        ContentDialogResult result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? apiKeyBox.Password.Trim() : null;
    }

    // A rejected key is refused; a network failure still saves it so an
    // offline machine can be set up and picks the usage up later.
    private async Task<bool> TrySaveOpenCodeGoKeyAsync(string home, string apiKey)
    {
        try
        {
            using OpenCodeGoUsageService service = new();
            await service.FetchWithKeyAsync(apiKey, CancellationToken.None);
        }
        catch (ProviderLoginRequiredException)
        {
            await ShowMessageAsync("API key rejected", "OpenCode Go did not accept this API key.");
            return false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"OpenCode Go key check failed: {ex.GetType().Name}");
        }

        if (!OpenCodeGoUsageService.SaveApiKey(home, apiKey))
        {
            await ShowMessageAsync("Could not save API key", "Windows Credential Manager refused to store the key.");
            return false;
        }

        return true;
    }

    private async void OnConnectBrowserClick(object sender, RoutedEventArgs e)
    {
        string extensionPath = Path.Combine(AppContext.BaseDirectory, "browser-extension");
        try
        {
            BrowserBridge.InstallHost();
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Could not connect the browser", ex.Message);
            return;
        }

        bool hasExtension = Directory.Exists(extensionPath);
        string steps = hasExtension
            ? "1. Open your browser's Extensions page (e.g. chrome://extensions).\n" +
              "2. Turn on Developer mode.\n" +
              $"3. Load unpacked and pick:\n{extensionPath}\n\n" +
              "Then open the Fluent AgentBar extension, sign in to a provider's site, and click Send."
            : "The host is registered, but the extension folder was not found next to the app. " +
              "Load the browser-extension folder from the source tree as an unpacked extension.";
        await ShowMessageAsync("Browser cookie bridge ready", steps);
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        ContentDialog dialog = new()
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = Root.XamlRoot
        };
        await dialog.ShowAsync();
    }

    private void OnWidgetGlowToggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        AppConfig config = AppConfigStore.Load();
        if (config.WidgetGlowEnabled != WidgetGlowToggle.IsOn)
        {
            config.WidgetGlowEnabled = WidgetGlowToggle.IsOn;
            AppConfigStore.Save(config);
        }
    }

    private async void OnStartupToggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        bool requested = StartupToggle.IsOn;
        if (WindowsStartupService.TrySetEnabled(requested, out string errorMessage))
        {
            return;
        }

        ApplyStartupState();
        await ShowMessageAsync("Could not update startup setting", errorMessage);
    }

    private void OnBackdropSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        AppConfig config = AppConfigStore.Load();
        string style = BackdropComboBox.SelectedIndex == 1 ? "solid" : "acrylic";
        if (!string.Equals(config.FlyoutStyle, style, StringComparison.OrdinalIgnoreCase))
        {
            config.FlyoutStyle = style;
            AppConfigStore.Save(config);
        }
    }

    private void OnRefreshIntervalValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_isApplyingConfig)
        {
            return;
        }

        AppConfig config = AppConfigStore.Load();
        double rawValue = double.IsNaN(args.NewValue) ? config.RefreshIntervalSeconds : args.NewValue;
        int seconds = (int)Math.Clamp(Math.Round(rawValue), 30, 3600);

        if (double.IsNaN(sender.Value) || Math.Abs(sender.Value - seconds) > 0.1)
        {
            _isApplyingConfig = true;
            try
            {
                sender.Value = seconds;
            }
            finally
            {
                _isApplyingConfig = false;
            }
        }

        if (config.RefreshIntervalSeconds != seconds)
        {
            config.RefreshIntervalSeconds = seconds;
            AppConfigStore.Save(config);
        }
    }

    private void UpdateContentPanelWidth()
    {
        double viewportWidth = SettingsScroll.ActualWidth;
        if (double.IsNaN(viewportWidth) || viewportWidth <= 0)
        {
            return;
        }

        double availableWidth = Math.Max(MinimumContentWidth, viewportWidth - (ContentSideMargin * 2));
        ContentPanel.Width = Math.Min(availableWidth, ContentPanel.MaxWidth);
    }

    public static void CloseInstance()
    {
        try
        {
            _instance?.Close();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    public static void ShowInstance()
    {
        try
        {
            _instance ??= new SettingsWindow();
            _instance._appWindow.Show();
            _instance.Activate();
            NativeMethods.ForceForeground(_instance._hwnd);
        }
        catch (Exception ex)
        {
            string logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Fluent AgentBar",
                "winui-settings-error.log"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath, ex.ToString());
            throw;
        }
    }

    private void ConfigureWindow()
    {
        SizeInt32 size = GetPhysicalWindowSize();
        _appWindow.Resize(size);

        DisplayArea displayArea = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 workArea = displayArea.WorkArea;
        int x = workArea.X + Math.Max(0, (workArea.Width - size.Width) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - size.Height) / 2);
        _appWindow.Move(new PointInt32(x, y));
    }

    private SizeInt32 GetPhysicalWindowSize()
    {
        uint dpi = NativeMethods.GetDpiForWindow(_hwnd);
        double scale = Math.Max(1.0, dpi / 96.0);
        return new SizeInt32(
            (int)Math.Round(WindowLogicalWidth * scale),
            (int)Math.Round(WindowLogicalHeight * scale)
        );
    }

    private static bool ShouldUseDarkTitleBar()
    {
        Windows.UI.Color background = new UISettings().GetColorValue(UIColorType.Background);
        return background.R < 128 && background.G < 128 && background.B < 128;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _geminiSignInCancellation?.Cancel();
        AppConfigStore.Changed -= OnConfigChanged;
        WindowsStartupService.Changed -= OnStartupChanged;
        if (ReferenceEquals(_instance, this))
        {
            _instance = null;
        }
    }
}
