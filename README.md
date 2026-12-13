# Fluent AgentBar

WinUI 3 Windows taskbar presence inspired by CodexBar, covering Codex, Claude, Gemini CLI, Cursor, Grok and OpenCode Go natively, plus 81 more providers through CodexBar's provider plugins.

Active app: `winui\FluentAgentBar.csproj`. Active verification: `.\scripts\verify-winui.ps1`.
The legacy C++ implementation in `src/` and `build.ps1` is kept only as a historical reference and should not be used for new WinUI validation.

This app provides:

- WinUI 3 taskbar widget and DPI-aware flyout for high-resolution Windows displays.
- Windows 11 Fluent surfaces with Mica-like settings and Acrylic-like flyouts.
- Explorer taskbar integration through WPF `WS_CHILD` widgets embedded in each
  taskbar, with automatic owned/topmost fallback if child adoption fails.
- One taskbar presence per detected primary/secondary Windows taskbar.
- Multi-provider profile support through separate `CODEX_HOME` / `CLAUDE_CONFIG_DIR` directories.
- Codex account discovery through `codex app-server`.
- Codex login per isolated profile through app-server browser auth.
- One-click Codex account switching from the flyout or taskbar context menu, with Codex force-close and reopen flow.
- Settings controls for startup, profile creation, rename, enable/disable, folder open, and refresh config.
- Claude usage through configured Claude CLI credential directories.
- Multiple Gemini accounts through Antigravity, plus Cursor and Grok usage through their existing tool sign-ins (see Supported providers).
- OpenCode Go usage through the subscription API key entered in Settings.
- Local token and USD cost summaries from Codex and Claude session logs and from opencode's local history for OpenCode Go.
- Local config at `%APPDATA%\Fluent AgentBar\config.json`.

Token statistics include active journals and older Codex sessions resumed within
the last seven days. Costs use the published standard API rates as an estimate;
they do not represent subscription charges or include Fast mode, 1-hour cache
writes, or long-context premiums.

Model prices update without an app release. Once a day AgentBar downloads
[LiteLLM's public price list](https://github.com/BerriAI/litellm/blob/main/model_prices_and_context_window.json)
and caches the Anthropic and OpenAI entries in
`%APPDATA%\Fluent AgentBar\model-pricing-cache.json`. When offline, or for a
model LiteLLM has not listed yet, a built-in table prices it by model family.
If a model has no known price at all, its tokens are still counted and the cost
reads as a minimum (`≥ $12.34`).

To fix a price by hand, create `%APPDATA%\Fluent AgentBar\pricing-overrides.json`.
Overrides beat every other source, match by model id prefix, and are reloaded
when the file changes. Prices are USD per million tokens; omitted cache prices
default to 0.1× (read) and 1.25× (write) the input price:

```jsonc
{
  "claude-opus-5-5": { "input": 4, "output": 20, "cacheRead": 0.2, "cacheWrite": 5 },
  "gpt-6-nova": { "input": 3, "output": 15 }
}
```

## Supported providers

Each profile names a provider and a home directory. Codex and Claude profiles get
their own app-managed folder, so the same machine can hold several accounts side by
side. Gemini profiles can track a specific Google account by email. Cursor and Grok
read the state of the installed tool, so their home is that tool's own directory.

| Provider | Credentials read from | Login action |
| --- | --- | --- |
| Codex | `CODEX_HOME`, by default `%APPDATA%\Fluent AgentBar\profiles\<profile>`; accounts and quotas come from `codex app-server` | `codex login` in a hidden console, which opens the browser flow |
| Claude | `CLAUDE_CONFIG_DIR`, by default `%USERPROFILE%\.claude` for the first profile and `%APPDATA%\Fluent AgentBar\profiles\claude-<profile>` afterwards | `claude /login` in a visible console |
| Gemini | `agy usage --json` on Antigravity 1.5.22 and later, or `agy -p /usage` on older supported versions. Profiles without an email follow the live sign-in and can fall back to `%USERPROFILE%\.gemini\oauth_creds.json` for supported Workspace accounts. | In **Settings → Add profile → Gemini**, import a detected account or choose **Sign in with another Google account**. |
| Cursor | `%APPDATA%\Cursor\auth.json` written by the `cursor-agent` CLI, or the session stored by the Cursor desktop app in `state.vscdb`; the freshest unexpired token wins | `cursor-agent login` in a visible console when the CLI is installed, otherwise opens <https://cursor.com/dashboard> and you sign in inside the Cursor app |
| Grok Build | `%USERPROFILE%\.grok`, written by the Grok CLI | `grok login` in a visible console; install the CLI from <https://x.ai/cli> (the published `install.sh` is macOS/Linux only) |
| OpenCode Go | the API key from <https://opencode.ai/console/go>, pasted when the profile is added and kept in Windows Credential Manager; quotas come from `GET https://opencode.ai/zen/go/v1/usage` | **API key** replaces the key (it is checked before it is saved) |

Codex and Claude expose a short rolling window plus a weekly window. Claude also
reports model-scoped weekly windows — a premium model such as Fable gets its own
weekly quota — which the flyout shows as a separate group under the account.

Gemini profiles show each account's 5-hour and weekly quotas. **Edit** a Gemini
profile to turn on **Show Claude and GPT models** for its Antigravity report.
AgentBar shares the Windows user-encrypted account files in
`%LOCALAPPDATA%\agy-accounts\accounts` with the `agy-account` rotation script.
It restores the previously active Antigravity sign-in after a temporary switch.
Removing a profile leaves its saved account available for import again.

With the optional local manager at `%LOCALAPPDATA%\agy-accounts\agy-account.ps1`,
choose **Switch** beside a saved Gemini account or right-click the widget and
select **Switch Gemini account**. **Active** identifies the account for new
Antigravity sessions. A switch waits for any temporary quota check to finish.
If Google requests verification, select the affected account, run `agy usage`
in a terminal, follow Google's verification link and click **Refresh**.
The flyout shows only the quota windows the provider reports.

If Claude limits usage checks, the flyout shows the next retry time and the
last reading for the same sign-in when available. A 429 alone does not require
signing in again.

OpenCode Go shows its rolling 5-hour, weekly and monthly windows. Its token
history and cost come from opencode's local store
(`%USERPROFILE%\.local\share\opencode\opencode.db`, read-only), counting only
turns sent through the `opencode-go` provider, so usage from other machines or
tools sharing the key is in the quota bars but not in the history. opencode
records those turns at $0, so the cost is recomputed from the Go price list
(`https://opencode.ai/zen/go/v1/models`, refreshed daily), including its
long-context prices and peak-hour multipliers.

Under the bars, OpenCode Go also shows the spend across every device using the
key ("All devices ≈ $37.50 / $50 this week"). Go limits are monthly dollar
allowances per model (on the Go plan $100 for DeepSeek V4.1 Flash, $60 for most
models, $15 for premium ones; a week is half of it), and the API only returns
percentages. AgentBar converts them with the allowance implied by the model mix
in the last 30 days of local opencode history, or $60 when there is none.

### Use the active Gemini account in T3 Code on Windows

T3 Code normally keeps a separate Google sign-in. To have one Antigravity
provider follow **Switch** in AgentBar, set it up once on the same PC.

1. Install the x64 .NET 8 runtime and the Antigravity CLI at its standard path,
   `%LOCALAPPDATA%\agy\bin\agy.exe`. Use a T3 provider signed in via **Google account**.
2. Keep the release's entire `T3Antigravity` folder in a stable location outside
   the CLI directory. In **Settings → Providers → Antigravity → Binary path**,
   select the `agy.exe` inside that folder. Leave other providers unchanged.
3. Use **Switch** in AgentBar. New agent sessions use the selected Windows
   account. For an existing thread, finish the current turn and use **Restart
   agent session** to pick up the change. T3's quota display can lag until
   the next provider refresh.

The launcher passes the T3 profile and conversations through to the local CLI.
It waits for AgentBar's temporary quota checks and lets the CLI read the
Windows sign-in directly. It does not import credentials into T3. Clearing
**Binary path** restores T3's default behavior.

### CodexBar plugin providers

The other providers (OpenRouter, xAI, DeepInfra, ElevenLabs, Perplexity, Notion,
T3 Chat, Zed, Devin, Mistral and ~70 more) run CodexBar's own provider plugins
(MIT, `winui/Plugins/`) on an embedded JavaScript engine (Jint). Pick one under
**More providers** when adding a profile, then fill **Setup** with the fields the
plugin asks for. Keys and cookies stay in Windows Credential Manager; requests
only go to the origins each plugin declares.

- Web-session providers take a pasted **Cookie header** (or a copied cURL
  request) from the browser's developer tools: browser cookie import is not
  available on Windows.
- **Devin** takes the `Authorization` and `x-cog-org-id` headers of a successful
  `billing/quota/usage` request on app.devin.ai (Usage & Limits page).
- **Mistral** takes the admin.mistral.ai Cookie header (`ory_session_*`, plus
  `csrftoken` for the Vibe fallback) and shows included API and Monthly Plan
  allowances, this month's API spend and tokens, and credits.

Devin and Mistral are native Swift providers in CodexBar; `tools/plugins/`
holds their ports to the plugin format. `python tools/import-codexbar-plugins.py
<CodexBar checkout>` refreshes the bundled plugins and `winui/Plugins/catalog.json`.

## Screenshots

![Fluent AgentBar flyout and taskbar widget](docs/images/fluent-agentbar-flyout-widget.png)

![Fluent AgentBar settings](docs/images/fluent-agentbar-settings.png)

![Fluent AgentBar taskbar context menu](docs/images/fluent-agentbar-taskbar-menu.png)

On first run, Fluent AgentBar may copy a legacy config from
`%APPDATA%\Codex SWBar Windows\config.json` when the current config file does
not exist. The active config path remains
`%APPDATA%\Fluent AgentBar\config.json`.

## Build

Requires the .NET 8 SDK.

```powershell
dotnet build winui\FluentAgentBar.csproj -c Debug -p:Platform=x64
```

The executable is written to `winui\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\FluentAgentBar.exe`.

Run the WinUI test suite with:

```powershell
dotnet test winui\FluentAgentBar.Tests\FluentAgentBar.Tests.csproj -c Debug
```

Run the full WinUI verification baseline with:

```powershell
.\scripts\verify-winui.ps1
```

`build.ps1` is the legacy C++ build path only; it is not the validation command for new WinUI work.

## Run

```powershell
.\winui\bin\x64\Debug\net8.0-windows10.0.19041.0\win-x64\FluentAgentBar.exe
```

The app starts in the background and creates a compact usage widget for each detected Windows taskbar. Left-click any widget to open the shared usage flyout. Right-click a widget for a context menu with Refresh now, Switch Codex account, Settings, Open config file, quick toggles (start with Windows, widget glow, acrylic flyout), and Exit. Launching the executable again focuses the existing instance's Settings window. Use `--show-settings` to show Settings explicitly, or `--show-flyout` to show the usage flyout.

## Multi-provider Profiles

Use Settings to add, rename, enable/disable, and log in profiles. `Settings`
updates refresh timing and the Claude provider toggle without opening the JSON.

You can still edit `%APPDATA%\Fluent AgentBar\config.json` directly:

```json
{
  "refreshIntervalSeconds": 300,
  "flyoutStyle": "acrylic",
  "profiles": [
    {
      "provider": "codex",
      "label": "Main",
      "home": "%APPDATA%\\Fluent AgentBar\\profiles\\main",
      "enabled": true
    },
    {
      "provider": "codex",
      "label": "Work",
      "home": "%APPDATA%\\Fluent AgentBar\\profiles\\work",
      "enabled": true
    },
    {
      "provider": "claude",
      "label": "Personal",
      "home": "%USERPROFILE%\\.claude",
      "enabled": true
    }
  ]
}
```

Each Codex profile is refreshed with its own `CODEX_HOME`. Each Claude profile
is refreshed with its own `CLAUDE_CONFIG_DIR`; the default Claude profile uses
`%USERPROFILE%\.claude` so an existing Claude CLI login is reused.
If `CLAUDE_CODE_OAUTH_TOKEN` is set, AgentBar uses it as the Claude OAuth access
token override for usage reads. The token is read from the process, user, or
machine environment and is not written to `.credentials.json`.

Use the profile card `Login` button to authenticate a profile. The app keeps
Codex credentials in that profile's `CODEX_HOME`, so it does not log out or
modify your normal `%USERPROFILE%\.codex` session. Claude login runs
`claude /login` with the profile's `CLAUDE_CONFIG_DIR`.

Use `Switch` in the flyout, or `Switch Codex account` from the taskbar context
menu, to promote a signed-in Codex profile into `%USERPROFILE%\.codex`. AgentBar
closes running Codex app sessions first and reopens Codex after the switch so
the desktop app picks up the new account.

## Current Limitations

- Codex account and quota RPC are wired through `codex app-server`.
- Codex profile login is implemented with app-server browser auth for the current local Codex CLI version.
- Claude quota parsing is wired through local Claude OAuth credentials or `CLAUDE_CODE_OAUTH_TOKEN`.
- Cookie import and OAuth repair flows are not ported yet.

## License

Licensed under the [MIT License](LICENSE).
