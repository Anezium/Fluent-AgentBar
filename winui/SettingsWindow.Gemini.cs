using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace FluentAgentBar;

public sealed partial class SettingsWindow
{
    private bool _isClosed;
    private CancellationTokenSource? _geminiSignInCancellation;

    // Same compact command dialog and themed controls as the other provider editors.
    private async Task AddGeminiAccountAsync(ProfileConfig? fromProfile = null)
    {
        string? existingEmail = fromProfile is null ? null : GeminiProfileSettings.Email(fromProfile);
        AntigravityAccountService accounts = AntigravityAccountService.Default;
        string? binary = GeminiUsageService.ResolveAntigravityBinary();
        using CancellationTokenSource detection = new();
        StackPanel accountRows = new() { Spacing = 8 };
        accountRows.Children.Add(new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Left });
        StackPanel content = new() { Spacing = 12, MinWidth = 320 };
        ContentDialog dialog = new()
        {
            Title = "Gemini accounts",
            Content = content,
            CloseButtonText = "Cancel",
            XamlRoot = Root.XamlRoot
        };
        content.Children.Add(new TextBlock
        {
            Text = "Detected accounts",
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 208,
            Content = accountRows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        TextBox nameBox = new() { Header = "Profile name (optional)", PlaceholderText = "Use the email name by default" };
        bool startSignIn = false;
        if (binary is not null)
        {
            if (existingEmail is not null)
            {
                content.Children.Add(GeminiHint($"To renew this profile, sign in as {existingEmail}."));
            }

            content.Children.Add(nameBox);
            Button signIn = new()
            {
                Content = existingEmail is null ? "Sign in with another Google account" : "Sign in with Google",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            signIn.Click += (_, _) =>
            {
                startSignIn = true;
                dialog.Hide();
            };
            content.Children.Add(signIn);
        }
        else
        {
            content.Children.Add(GeminiHint("Install the Antigravity CLI (agy) to sign in or refresh Gemini quota."));
        }

        AntigravityAccount? selected = null;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                IReadOnlyList<AntigravityAccount> detected = await accounts.DetectAsync(detection.Token);
                if (detection.IsCancellationRequested || _isClosed)
                {
                    return;
                }

                HashSet<string> tracked = KnownGeminiAccounts(AppConfigStore.Load())
                    .Select(account => account.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
                accountRows.Children.Clear();
                foreach (AntigravityAccount account in detected.Where(account => !tracked.Contains(account.Email)))
                {
                    StackPanel accountDetails = new() { Spacing = 4 };
                    accountDetails.Children.Add(new TextBlock { Text = $"Import {account.Label}", TextWrapping = TextWrapping.Wrap });
                    accountDetails.Children.Add(GeminiHint(account.Email));
                    Button import = new()
                    {
                        Content = accountDetails,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left
                    };
                    import.Click += (_, _) =>
                    {
                        selected = account;
                        dialog.Hide();
                    };
                    accountRows.Children.Add(import);
                }

                if (accountRows.Children.Count == 0)
                {
                    accountRows.Children.Add(GeminiHint("No untracked Google accounts found."));
                }
            }
            catch (OperationCanceledException) when (detection.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Antigravity account detection failed: {ex.GetType().Name}");
                if (!detection.IsCancellationRequested && !_isClosed)
                {
                    accountRows.Children.Clear();
                    accountRows.Children.Add(GeminiHint("Could not read the detected accounts."));
                }
            }
        };

        await dialog.ShowAsync();
        detection.Cancel();
        if (_isClosed)
        {
            return;
        }

        if (selected is { } accountToImport)
        {
            try
            {
                await accounts.ImportAsync(accountToImport, CancellationToken.None);
                SaveGeminiAccount(accountToImport);
            }
            catch (Exception ex)
            {
                await ShowGeminiAccountErrorAsync("Could not import Gemini account", ex);
            }
        }
        else if (startSignIn && binary is not null)
        {
            string? label = string.IsNullOrWhiteSpace(nameBox.Text) ? null : nameBox.Text.Trim();
            await SignInGeminiAccountAsync(binary, label);
        }
    }

    private async Task SignInGeminiAccountAsync(string binary, string? label)
    {
        using CancellationTokenSource cancellation = new();
        _geminiSignInCancellation = cancellation;
        StackPanel content = new() { Spacing = 12, MinWidth = 320 };
        content.Children.Add(new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Left });
        content.Children.Add(GeminiHint("Follow the Antigravity window to sign in with Google. Waiting up to five minutes."));
        ContentDialog progress = new()
        {
            Title = "Sign in to Gemini",
            Content = content,
            CloseButtonText = "Cancel",
            XamlRoot = Root.XamlRoot
        };

        Task<AntigravityAccount>? signIn = null;
        bool closing = false;
        List<AntigravityAccount> known = KnownGeminiAccounts(AppConfigStore.Load());
        progress.Opened += async (_, _) =>
        {
            signIn = AntigravityAccountService.Default.SignInAsync(label, known,
                () => ProfileLoginService.StartAntigravityLogin(binary), cancellation.Token);
            await WaitForSignInCleanupAsync(signIn);
            if (!closing && !_isClosed)
            {
                progress.Hide();
            }
        };
        progress.Closing += async (_, args) =>
        {
            closing = true;
            if (signIn is { IsCompleted: false } pending)
            {
                var deferral = args.GetDeferral();
                try
                {
                    cancellation.Cancel();
                    await WaitForSignInCleanupAsync(pending);
                }
                finally
                {
                    deferral.Complete();
                }
            }
        };

        try
        {
            await progress.ShowAsync();
            if (signIn is not null)
            {
                SaveGeminiAccount(await signIn);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await ShowGeminiAccountErrorAsync("Could not sign in to Gemini", ex);
        }
        finally
        {
            cancellation.Cancel();
            _geminiSignInCancellation = null;
        }
    }

    private static async Task WaitForSignInCleanupAsync(Task signIn)
    {
        try
        {
            await signIn;
        }
        catch (Exception)
        {
            // The caller reports the outcome after the dialog closes.
        }
    }

    private void SaveGeminiAccount(AntigravityAccount account)
    {
        if (_isClosed)
        {
            return;
        }

        AppConfig config = AppConfigStore.Load();
        if (FindGeminiProfile(config, account.Email) is null)
        {
            config.Profiles.Add(GeminiProfileSettings.Create(account));
        }

        // Re-signing in keeps the existing profile and its preferences and triggers refresh.
        AppConfigStore.Save(config);
    }

    private async Task EditGeminiProfileAsync(int profileIndex)
    {
        AppConfig config = AppConfigStore.Load();
        if (profileIndex >= config.Profiles.Count || !AppConfigStore.IsProvider(config.Profiles[profileIndex], "gemini"))
        {
            return;
        }

        ProfileConfig profile = config.Profiles[profileIndex];
        string? email = GeminiProfileSettings.Email(profile);
        string previousLabel = profile.Label;
        TextBox name = new() { Header = "Profile name", Text = profile.Label };
        ToggleSwitch otherModels = new()
        {
            Header = "Show Claude and GPT models",
            IsOn = GeminiProfileSettings.ShowOtherModels(profile)
        };
        StackPanel content = new() { Spacing = 12, MinWidth = 320 };
        content.Children.Add(GeminiHint(email ?? "Follows the active Antigravity or Gemini CLI sign-in."));
        content.Children.Add(name);
        content.Children.Add(otherModels);
        ContentDialog dialog = new()
        {
            Title = "Edit Gemini profile",
            Content = content,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(name.Text))
        {
            return;
        }

        config = AppConfigStore.Load();
        ProfileConfig? current = email is not null
            ? FindGeminiProfile(config, email)
            : config.Profiles.FirstOrDefault(candidate => AppConfigStore.IsProvider(candidate, "gemini") &&
                GeminiProfileSettings.Email(candidate) is null && candidate.Label == previousLabel && candidate.Home == profile.Home);
        if (current is not null)
        {
            current.Label = name.Text.Trim();
            GeminiProfileSettings.SetShowOtherModels(current, otherModels.IsOn);
            AppConfigStore.Save(config);
        }
    }

    private async Task ShowGeminiAccountErrorAsync(string title, Exception exception)
    {
        System.Diagnostics.Debug.WriteLine($"{title}: {exception.GetType().Name}");
        if (!_isClosed)
        {
            string message = exception is ProviderLoginRequiredException or InvalidOperationException or TimeoutException
                ? exception.Message
                : "Check that Antigravity is installed and try again.";
            await ShowMessageAsync(title, message);
        }
    }

    private static ProfileConfig? FindGeminiProfile(AppConfig config, string email) => config.Profiles.FirstOrDefault(profile =>
        AppConfigStore.IsProvider(profile, "gemini") && AntigravityAccountService.SameEmail(GeminiProfileSettings.Email(profile), email));

    private static List<AntigravityAccount> KnownGeminiAccounts(AppConfig config) => config.Profiles
        .Where(profile => AppConfigStore.IsProvider(profile, "gemini"))
        .Select(profile => (profile.Label, Email: GeminiProfileSettings.Email(profile)))
        .Where(profile => profile.Email is not null)
        .Select(profile => new AntigravityAccount(profile.Email!, profile.Label))
        .ToList();

    private static TextBlock GeminiHint(string text) => new()
    {
        Text = text,
        TextWrapping = TextWrapping.Wrap,
        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
    };
}
