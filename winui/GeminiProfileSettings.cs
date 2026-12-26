namespace FluentAgentBar;

internal static class GeminiProfileSettings
{
    private const string EmailKey = "email";
    private const string ShowOtherModelsKey = "showOtherModels";

    internal static string? Email(ProfileConfig profile) =>
        profile.Settings?.TryGetValue(EmailKey, out string? email) == true && !string.IsNullOrWhiteSpace(email)
            ? email.Trim()
            : null;

    internal static bool ShowOtherModels(ProfileConfig profile) =>
        profile.Settings?.TryGetValue(ShowOtherModelsKey, out string? setting) == true &&
        bool.TryParse(setting, out bool enabled) && enabled;

    internal static void SetShowOtherModels(ProfileConfig profile, bool enabled) =>
        (profile.Settings ??= [])[ShowOtherModelsKey] = enabled ? "true" : "false";

    internal static ProfileConfig Create(AntigravityAccount account) => new()
    {
        Provider = "gemini",
        Label = account.Label,
        Home = AppConfigStore.DefaultGeminiHome,
        Settings = new() { [EmailKey] = account.Email }
    };
}
