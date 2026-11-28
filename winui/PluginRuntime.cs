using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Jint;
using Jint.Native;
using JsonParser = Jint.Native.Json.JsonParser;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace FluentAgentBar;

// Static description of a CodexBar provider plugin, read from the object the
// script passes to defineProvider (functions dropped).
internal sealed record PluginSettingDefinition(string Key, string Title, string? Subtitle, bool Secure);

internal sealed record PluginEndpoint(string? Url, string? Setting, string Policy);

internal sealed record PluginAuthDefinition(string Type, string Header, string Secret, string? Scheme);

internal sealed record PluginDefinition(
    string Id,
    string Name,
    IReadOnlyList<PluginEndpoint> Endpoints,
    PluginAuthDefinition? Auth,
    IReadOnlyList<PluginSettingDefinition> Settings,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> CookieDomains)
{
    public bool UsesCookies => Capabilities.Contains("browser-cookies");

    // CodexBar's Swift descriptors fill base-URL settings with the provider's
    // default endpoint before the script runs; here the script's own https
    // literals stand in for those defaults while the setting is left empty.
    public IReadOnlyList<string> DefaultOrigins { get; init; } = [];

    // Settings CodexBar's host fills itself (localised messages, app version);
    // they are not shown to the user.
    internal static readonly IReadOnlySet<string> HostFilledSettings =
        new HashSet<string>(StringComparer.Ordinal) { "MESSAGES", "CLIENT_VERSION", "DEVIN_ORG_CANDIDATES" };
}

// What one profile hands a plugin: plain settings, secrets (API keys, manual
// cookies) and the Cookie header pasted in Settings for cookie plugins.
internal sealed record PluginInputs(
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyDictionary<string, string> Secrets,
    string? CookieHeader,
    IPluginStorage? Storage = null);

internal interface IPluginStorage
{
    string? Get(string key);
    void Set(string key, string value);
    void Remove(string key);
}

// A classified plugin failure (ctx.fail.*) or a script/host error.
internal sealed class PluginFailureException : Exception
{
    public PluginFailureException(string kind, string message) : base(message)
    {
        Kind = kind;
    }

    public string Kind { get; }

    public bool IsCredentialProblem => Kind is "authentication-expired" or "missing-credential";
}

// Runs CodexBar's bundled JavaScript provider plugins on Jint, re-creating
// the host half of CodexBar's plugin contract (codexbar-plugin.d.ts): the
// prelude builds ctx from the host functions installed here, every request
// goes through HttpClient restricted to the plugin's declared origins, and
// the auth header is injected by the host so the plugin never sees where the
// key goes. Browser cookies are manual only on Windows: the user pastes a
// Cookie header, which is served as the single cookie session.
internal sealed class PluginRuntime : IDisposable
{
    private const string FailureMarker = "__CODEXBAR_FAILURE_V2__:";
    private const int ResponseSizeLimit = 8 * 1024 * 1024;
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(150);
    private static readonly int[] RetryableStatuses = [408, 425, 429, 500, 502, 503, 504];
    private static readonly ConcurrentDictionary<string, (string Json, DateTimeOffset ExpiresAt)> MemoryCache = new();

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public PluginRuntime()
        : this(new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            // Redirects are followed by the host, and only within declared origins.
            AllowAutoRedirect = false
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        }, ownsHttpClient: true)
    {
    }

    // Test seam: requests go to the injected client; clock and retry delay are replaceable.
    internal PluginRuntime(
        HttpClient httpClient,
        bool ownsHttpClient = false,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _httpClient = httpClient;
        _ownsHttpClient = ownsHttpClient;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static PluginDefinition LoadDefinition(string script)
    {
        Engine engine = CreateEngine(CancellationToken.None);
        ObjectInstance definition = Define(engine, script);
        return ParseDefinition(new Jint.Native.Json.JsonSerializer(engine).Serialize(definition).ToString(), script);
    }

    // Runs fetchUsage and returns its result as JSON (Dates become ISO strings).
    internal async Task<string> FetchJsonAsync(string script, PluginInputs inputs, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(OverallTimeout);
        CancellationToken token = timeout.Token;

        Engine engine = CreateEngine(token);
        ObjectInstance definitionObject = Define(engine, script);
        PluginDefinition definition = ParseDefinition(
            new Jint.Native.Json.JsonSerializer(engine).Serialize(definitionObject).ToString(),
            script);
        // The host owns the auth header, so a missing key is known before
        // the script runs (CodexBar reports it as a missing credential).
        if (definition.Auth is { } auth &&
            !(inputs.Secrets.TryGetValue(auth.Secret, out string? key) && !string.IsNullOrWhiteSpace(key)) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(auth.Secret)))
        {
            string title = definition.Settings.FirstOrDefault(setting => setting.Key == auth.Secret)?.Title ?? "API key";
            string what = title.Contains(definition.Name, StringComparison.OrdinalIgnoreCase)
                ? title
                : $"{definition.Name} {title}";
            throw new PluginFailureException("missing-credential", $"Add the {what} in Settings.");
        }

        FetchSession session = new(this, engine, definition, inputs, token);
        return await session.RunAsync(definitionObject);
    }

    private static Engine CreateEngine(CancellationToken cancellationToken)
    {
        return new Engine(options =>
        {
            options.LimitRecursion(512);
            options.CancellationToken(cancellationToken);
            options.Culture = CultureInfo.GetCultureInfo("en-US");
            options.TimeZone = TimeZoneInfo.Local;
            options.Strict = false;
        });
    }

    private static ObjectInstance Define(Engine engine, string script)
    {
        ObjectInstance? captured = null;
        engine.SetValue("defineProvider", new ClrFunction(engine, "defineProvider", (_, args) =>
        {
            if (captured is not null)
            {
                throw new JavaScriptException(engine.Intrinsics.Error, "defineProvider may be called once");
            }

            captured = args.Length > 0 && args[0] is ObjectInstance value
                ? value
                : throw new JavaScriptException(engine.Intrinsics.TypeError, "defineProvider requires an object");
            return JsValue.Undefined;
        }));
        engine.Execute(script);
        return captured ?? throw new PluginFailureException("script", "The plugin did not call defineProvider.");
    }

    internal static PluginDefinition ParseDefinition(string json, string? script = null)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string id = root.GetProperty("id").GetString() ?? throw new PluginFailureException("script", "Plugin id is missing.");

        List<PluginEndpoint> endpoints = [];
        if (root.TryGetProperty("endpoints", out JsonElement endpointArray) && endpointArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement endpoint in endpointArray.EnumerateArray())
            {
                if (endpoint.ValueKind == JsonValueKind.String)
                {
                    endpoints.Add(new PluginEndpoint(endpoint.GetString(), null, "https"));
                }
                else if (endpoint.ValueKind == JsonValueKind.Object)
                {
                    endpoints.Add(new PluginEndpoint(
                        null,
                        String(endpoint, "setting"),
                        String(endpoint, "policy") ?? "https"));
                }
            }
        }

        PluginAuthDefinition? auth = null;
        if (root.TryGetProperty("auth", out JsonElement authElement) && authElement.ValueKind == JsonValueKind.Object)
        {
            string type = String(authElement, "type") ?? "bearer";
            string header = type switch
            {
                "x-api-key" => "x-api-key",
                "header" => String(authElement, "header") ?? "Authorization",
                _ => "Authorization"
            };
            auth = new PluginAuthDefinition(type, header, String(authElement, "secret") ?? string.Empty, String(authElement, "scheme"));
        }

        List<PluginSettingDefinition> settings = [];
        if (root.TryGetProperty("settings", out JsonElement settingArray) && settingArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement setting in settingArray.EnumerateArray())
            {
                string? key = String(setting, "key");
                if (key is null)
                {
                    continue;
                }

                settings.Add(new PluginSettingDefinition(
                    key,
                    String(setting, "title") ?? key,
                    String(setting, "subtitle"),
                    string.Equals(String(setting, "type"), "secure", StringComparison.Ordinal)));
            }
        }

        return new PluginDefinition(
            id,
            String(root, "name") ?? id,
            endpoints,
            auth,
            settings,
            Strings(root, "capabilities"),
            Strings(root, "cookieDomains"))
        {
            DefaultOrigins = script is null ? [] : ScriptOrigins(script)
        };
    }

    private static IReadOnlyList<string> ScriptOrigins(string script)
    {
        return System.Text.RegularExpressions.Regex.Matches(script, "[\"'`](https://[A-Za-z0-9.-]+(?::\\d+)?)[/\"'`]")
            .Select(match => match.Groups[1].Value.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string? String(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static IReadOnlyList<string> Strings(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .ToList();
    }

    internal static string NormalizeCookieHeader(string raw) => FetchSession.NormalizeCookieHeader(raw);

    internal static string Preview(string text, int length = 160)
    {
        string single = text.ReplaceLineEndings(" ");
        return single.Length <= length ? single : single[..length] + "…";
    }

    // One fetchUsage call: owns the engine, the queue of host completions and
    // the cookie sessions issued during the call. Every engine call happens on
    // RunAsync's logical thread; HTTP work only posts completions back.
    private sealed class FetchSession
    {
        private readonly PluginRuntime _runtime;
        private readonly Engine _engine;
        private readonly PluginDefinition _definition;
        private readonly PluginInputs _inputs;
        private readonly CancellationToken _token;
        private readonly Channel<Action> _completions = Channel.CreateUnbounded<Action>();
        private readonly Dictionary<string, string> _cookieSessions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _visitedCookieDomains = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _redactions;
        private int _outstanding;

        public FetchSession(PluginRuntime runtime, Engine engine, PluginDefinition definition, PluginInputs inputs, CancellationToken token)
        {
            _runtime = runtime;
            _engine = engine;
            _definition = definition;
            _inputs = inputs;
            _token = token;
            _redactions = inputs.Secrets.Values
                .Concat(inputs.CookieHeader is null ? [] : [inputs.CookieHeader])
                .Where(value => value.Length >= 6)
                .ToList();
        }

        public async Task<string> RunAsync(ObjectInstance definitionObject)
        {
            JsValue prelude = _engine.Evaluate(PluginCatalog.ReadPrelude());
            ObjectInstance ctx = new JsObject(_engine);
            ctx.Set("__codexbarNowMillis", _runtime._clock().ToUnixTimeMilliseconds());
            ctx.Set("env", BuildEnv());
            _engine.Invoke(prelude, JsValue.Undefined, [ctx, BuildHost()]);

            string? resultJson = null;
            JsValue? failure = null;
            bool done = false;
            JsValue runner = _engine.Evaluate(
                "(function (def, ctx, ok, bad) {" +
                "  return Promise.resolve().then(function () { return def.fetchUsage(ctx); })" +
                "    .then(function (v) { ok(JSON.stringify(v === undefined ? null : v)); }, function (e) { bad(e); });" +
                "})");
            ClrFunction ok = new(_engine, "ok", (_, args) =>
            {
                resultJson = args[0].AsString();
                done = true;
                return JsValue.Undefined;
            });
            ClrFunction bad = new(_engine, "bad", (_, args) =>
            {
                failure = args.Length > 0 ? args[0] : JsValue.Undefined;
                done = true;
                return JsValue.Undefined;
            });
            _engine.Invoke(runner, JsValue.Undefined, [definitionObject, ctx, ok, bad]);

            while (true)
            {
                _engine.Advanced.ProcessTasks();
                if (done)
                {
                    break;
                }

                if (_outstanding == 0)
                {
                    throw new PluginFailureException("script", "The plugin stopped without returning usage.");
                }

                Action completion = await _completions.Reader.ReadAsync(_token);
                _outstanding--;
                completion();
            }

            if (failure is not null)
            {
                throw ToFailure(failure);
            }

            return resultJson ?? "null";
        }

        private PluginFailureException ToFailure(JsValue error)
        {
            string message = error is ObjectInstance errorObject && errorObject.Get("message") is JsString text
                ? text.ToString()
                : error.ToString();
            message = Redact(message);
            if (message.StartsWith(FailureMarker, StringComparison.Ordinal))
            {
                string[] parts = message[FailureMarker.Length..].Split(':', 3);
                if (parts.Length == 3)
                {
                    return new PluginFailureException(parts[0], parts[2]);
                }
            }

            string kind = error is ObjectInstance withClass && withClass.Get("transportClass") is JsString
                ? "network-failure"
                : "script";
            return new PluginFailureException(kind, message);
        }

        private string Redact(string text)
        {
            foreach (string secret in _redactions)
            {
                text = text.Replace(secret, "•••", StringComparison.Ordinal);
            }

            return text;
        }

        private ObjectInstance BuildEnv()
        {
            JsObject env = new(_engine);
            env.Set("timeZone", LocalIanaTimeZone());
            env.Set("supportsIconProvider", false);
            env.Set("supportsMenuBarItems", false);
            return env;
        }

        private ObjectInstance BuildHost()
        {
            JsObject host = new(_engine);
            host.Set("cookieBrowserNames", "none on Windows (paste a Cookie header in Fluent AgentBar Settings)");
            Add(host, "settingGet", SettingGet);
            Add(host, "storage", Storage);
            Add(host, "pct", (_, args) => Percent(Number(args, 0), Number(args, 1)));
            Add(host, "amountFromPercent", (_, args) => Number(args, 0) / 100 * Number(args, 1));
            Add(host, "isDetailLabel", (_, args) => IsDetailLabel(Arg(args, 0).ToString()));
            Add(host, "formatCurrency", (_, args) => FormatCurrency(Number(args, 0), Arg(args, 1).ToString()));
            Add(host, "nextDailyReset", (_, args) => _runtime.NextDailyReset(Arg(args, 0).ToString(), (int)Number(args, 1)));
            Add(host, "addMonths", (_, args) => AddMonths(Number(args, 0), (int)Number(args, 1), Arg(args, 2).ToString()));
            Add(host, "http", Http);
            Add(host, "cookieAvailability", (_, args) =>
            {
                CheckCookieDomain(Arg(args, 0).ToString());
                return string.IsNullOrWhiteSpace(_inputs.CookieHeader) ? "off" : "manual";
            });
            Add(host, "acceptCookie", (_, _) => JsValue.Undefined);
            Add(host, "rejectCookie", (_, _) => JsValue.Undefined);
            Add(host, "cookieSession", CookieSession);
            Add(host, "cookieHeader", CookieHeader);
            Add(host, "cacheGet", (_, args) =>
            {
                string key = _definition.Id + "\n" + Arg(args, 0);
                if (MemoryCache.TryGetValue(key, out (string Json, DateTimeOffset ExpiresAt) entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
                {
                    return new JsonParser(_engine).Parse(entry.Json);
                }

                MemoryCache.TryRemove(key, out (string Json, DateTimeOffset ExpiresAt) _);
                return JsValue.Undefined;
            });
            Add(host, "cacheSet", (_, args) =>
            {
                double ttl = Number(args, 2);
                if (double.IsFinite(ttl) && ttl > 0)
                {
                    string json = new Jint.Native.Json.JsonSerializer(_engine).Serialize(Arg(args, 1)).ToString();
                    MemoryCache[_definition.Id + "\n" + Arg(args, 0)] =
                        (json, DateTimeOffset.UtcNow.AddSeconds(Math.Min(ttl, 86400)));
                }

                return JsValue.Undefined;
            });
            Add(host, "log", (_, args) =>
            {
                Debug.WriteLine($"[plugin {_definition.Id}] {Redact(Arg(args, 0).ToString())}");
                return JsValue.Undefined;
            });
            return host;
        }

        private void Add(ObjectInstance target, string name, Func<JsValue, JsValue[], JsValue> body)
        {
            target.Set(name, new ClrFunction(_engine, name, body));
        }

        private static JsValue Arg(JsValue[] args, int index)
        {
            return index < args.Length ? args[index] : JsValue.Undefined;
        }

        private static double Number(JsValue[] args, int index)
        {
            JsValue value = Arg(args, index);
            return value.IsNumber() ? value.AsNumber() : double.NaN;
        }

        private JavaScriptException Error(string message)
        {
            return new JavaScriptException(_engine.Intrinsics.Error, message);
        }

        private JsValue SettingGet(JsValue thisObject, JsValue[] args)
        {
            string key = Arg(args, 0).ToString();
            bool secure = Arg(args, 1).IsBoolean() && Arg(args, 1).AsBoolean();
            if (!_definition.Settings.Any(setting => setting.Key == key && setting.Secure == secure))
            {
                throw Error($"{(secure ? "secret" : "plain")} setting '{key}' is not declared");
            }

            IReadOnlyDictionary<string, string> values = secure ? _inputs.Secrets : _inputs.Settings;
            string? value = values.TryGetValue(key, out string? stored) && !string.IsNullOrWhiteSpace(stored)
                ? stored.Trim()
                : Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(value) ? JsValue.Null : value.Trim();
        }

        private JsValue Storage(JsValue thisObject, JsValue[] args)
        {
            if (!_definition.Capabilities.Contains("persistent-storage") || _inputs.Storage is null)
            {
                throw Error("persistent storage is unavailable or not declared");
            }

            string key = Arg(args, 1).ToString();
            switch (Arg(args, 0).ToString())
            {
                case "get":
                    return _inputs.Storage.Get(key) is string stored ? stored : JsValue.Null;
                case "set":
                    _inputs.Storage.Set(key, Arg(args, 2).ToString());
                    return JsValue.Undefined;
                case "remove":
                    _inputs.Storage.Remove(key);
                    return JsValue.Undefined;
                default:
                    throw Error("unknown storage operation");
            }
        }

        private string CheckCookieDomain(string domain)
        {
            string normalized = domain.Trim().TrimStart('.').ToLowerInvariant();
            if (!_definition.UsesCookies ||
                !_definition.CookieDomains.Any(declared =>
                    string.Equals(declared.TrimStart('.'), normalized, StringComparison.OrdinalIgnoreCase)))
            {
                throw Error("cookie domain is not declared");
            }

            return normalized;
        }

        // Manual mode: the pasted Cookie header is one session, served once
        // and pinned to the first domain asked for.
        private JsValue CookieSession(JsValue thisObject, JsValue[] args)
        {
            string domain = CheckCookieDomain(Arg(args, 0).ToString());
            JsValue resolve = Arg(args, 2);
            JsValue reject = Arg(args, 3);
            string payload = "null";
            bool cachedOnly = Arg(args, 1).IsBoolean() && Arg(args, 1).AsBoolean();
            if (!cachedOnly && !string.IsNullOrWhiteSpace(_inputs.CookieHeader) && _visitedCookieDomains.Count == 0 &&
                _visitedCookieDomains.Add(domain))
            {
                string id = Guid.NewGuid().ToString("N");
                _cookieSessions[id] = NormalizeCookieHeader(_inputs.CookieHeader);
                payload = JsonSerializerString(new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["header"] = _cookieSessions[id],
                    ["source"] = "manual",
                    ["origin"] = "https://" + domain
                });
            }

            Post(() => _engine.Invoke(resolve, JsValue.Undefined, [payload]));
            _ = reject;
            return JsValue.Undefined;
        }

        private JsValue CookieHeader(JsValue thisObject, JsValue[] args)
        {
            CheckCookieDomain(Arg(args, 0).ToString());
            JsValue resolve = Arg(args, 2);
            JsValue reject = Arg(args, 3);
            if (string.IsNullOrWhiteSpace(_inputs.CookieHeader))
            {
                JsValue error = _engine.Intrinsics.Error.Construct(
                    "No Cookie header is saved for this profile. Paste one in Settings.");
                Post(() => _engine.Invoke(reject, JsValue.Undefined, [error]));
            }
            else
            {
                string header = NormalizeCookieHeader(_inputs.CookieHeader);
                Post(() => _engine.Invoke(resolve, JsValue.Undefined, [header]));
            }

            return JsValue.Undefined;
        }

        // Accepts a bare "a=b; c=d" header, a "Cookie: ..." line or a copied
        // cURL command, and keeps only the cookie pairs.
        internal static string NormalizeCookieHeader(string raw)
        {
            string text = raw.Trim();
            int curlCookie = text.IndexOf("-H 'cookie:", StringComparison.OrdinalIgnoreCase);
            if (curlCookie < 0)
            {
                curlCookie = text.IndexOf("-H \"cookie:", StringComparison.OrdinalIgnoreCase);
            }

            if (curlCookie >= 0)
            {
                char quote = text[curlCookie + 3];
                int start = curlCookie + "-H 'cookie:".Length;
                int end = text.IndexOf(quote, start);
                text = (end > start ? text[start..end] : text[start..]).Trim();
            }
            else if (text.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase))
            {
                text = text["cookie:".Length..].Trim();
            }

            return text.Trim().Trim('\'', '"');
        }

        private void Post(Action completion)
        {
            _outstanding++;
            _completions.Writer.TryWrite(completion);
        }

        private JsValue Http(JsValue thisObject, JsValue[] args)
        {
            string url = Arg(args, 0).ToString();
            string optionsJson = Arg(args, 1) is ObjectInstance options
                ? new Jint.Native.Json.JsonSerializer(_engine).Serialize(options).ToString()
                : "{}";
            string method = Arg(args, 2).ToString();
            bool wantsJson = Arg(args, 3).IsBoolean() && Arg(args, 3).AsBoolean();
            JsValue resolve = Arg(args, 4);
            JsValue reject = Arg(args, 5);

            _outstanding++;
            _ = Task.Run(async () =>
            {
                Action completion;
                try
                {
                    string payload = await PerformAsync(url, optionsJson, method, wantsJson);
                    completion = () => _engine.Invoke(resolve, JsValue.Undefined, [new JsonParser(_engine).Parse(payload)]);
                }
                catch (Exception ex)
                {
                    string failure = FailurePayload(ex);
                    completion = () => _engine.Invoke(reject, JsValue.Undefined, [new JsonParser(_engine).Parse(failure)]);
                }

                _completions.Writer.TryWrite(completion);
            });
            return JsValue.Undefined;
        }

        private string FailurePayload(Exception ex)
        {
            Dictionary<string, object> payload = new() { ["message"] = Redact(ex.Message) };
            switch (ex)
            {
                case HostHttpStatusException status:
                    payload["status"] = status.Status;
                    payload["transportClass"] = "http";
                    payload["retryable"] = RetryableStatuses.Contains(status.Status);
                    break;
                case HostPolicyException:
                    break;
                case OperationCanceledException when !_token.IsCancellationRequested:
                    payload["message"] = "The request timed out.";
                    payload["transportClass"] = "timeout";
                    payload["retryable"] = true;
                    break;
                case OperationCanceledException:
                    payload["transportClass"] = "cancelled";
                    payload["retryable"] = false;
                    break;
                case HttpRequestException http:
                    payload["transportClass"] = TransportClass(http);
                    payload["retryable"] = true;
                    break;
                default:
                    payload["transportClass"] = "other";
                    payload["retryable"] = false;
                    break;
            }

            return JsonSerializerString(payload);
        }

        private static string TransportClass(HttpRequestException exception)
        {
            for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
            {
                if (inner is SocketException socket)
                {
                    return socket.SocketErrorCode switch
                    {
                        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "dns",
                        SocketError.NetworkUnreachable or SocketError.NetworkDown => "offline",
                        _ => "connection"
                    };
                }

                if (inner is System.Security.Authentication.AuthenticationException)
                {
                    return "tls";
                }
            }

            return exception.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns",
                HttpRequestError.SecureConnectionError => "tls",
                HttpRequestError.ConnectionError => "connection",
                _ => "other"
            };
        }

        private async Task<string> PerformAsync(string url, string optionsJson, string method, bool wantsJson)
        {
            using JsonDocument optionsDocument = JsonDocument.Parse(optionsJson);
            JsonElement options = optionsDocument.RootElement;
            bool retry = options.TryGetProperty("retryPolicy", out JsonElement retryPolicy) &&
                retryPolicy.ValueKind == JsonValueKind.String &&
                retryPolicy.GetString() == "transientIdempotent" &&
                method == "GET";

            Task<HostResponse> primaryTask = SendWithRetryAsync(url, options, method, retry, timeoutCap: null);
            Task<HostResponse?>? optionalTask = null;
            if (options.TryGetProperty("optionalRequest", out JsonElement optional) && optional.ValueKind == JsonValueKind.Object)
            {
                if (method != "GET")
                {
                    throw new HostPolicyException("optional request requires a GET primary");
                }

                string optionalUrl = optional.GetProperty("url").GetString() ?? string.Empty;
                string optionalMethod = optional.TryGetProperty("method", out JsonElement m) ? m.GetString() ?? "GET" : "GET";
                JsonElement optionalOptions = optional.TryGetProperty("options", out JsonElement o) ? o.Clone() : default;
                optionalTask = SendOptionalAsync(optionalUrl, optionalOptions, optionalMethod);
            }

            HostResponse primary = await primaryTask;
            HostResponse? optionalResponse = null;
            if (optionalTask is not null && primary.Status is >= 200 and < 300)
            {
                optionalResponse = await optionalTask;
                if (optionalResponse is { Status: < 200 or >= 300 })
                {
                    optionalResponse = null;
                }
            }

            using MemoryStream buffer = new();
            using (Utf8JsonWriter writer = new(buffer))
            {
                WriteResponse(writer, primary, wantsJson, optionalTask is not null, optionalResponse);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }

        private async Task<HostResponse?> SendOptionalAsync(string url, JsonElement options, string method)
        {
            try
            {
                return await SendWithRetryAsync(url, options, method, retry: false, timeoutCap: TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_token.IsCancellationRequested)
            {
                return null;
            }
        }

        private static void WriteResponse(Utf8JsonWriter writer, HostResponse response, bool wantsJson, bool hasOptional, HostResponse? optional)
        {
            writer.WriteStartObject();
            writer.WriteNumber("status", response.Status);
            writer.WriteString("url", response.Url);
            writer.WriteStartObject("headers");
            foreach ((string name, string value) in response.Headers)
            {
                writer.WriteString(name, value);
            }

            writer.WriteEndObject();
            if (wantsJson)
            {
                try
                {
                    using JsonDocument body = JsonDocument.Parse(response.Body);
                    writer.WritePropertyName("json");
                    body.WriteTo(writer);
                }
                catch (JsonException)
                {
                    throw new HostPolicyException("response was not valid JSON");
                }
            }
            else
            {
                writer.WriteString("bodyText", response.Body);
            }

            if (hasOptional)
            {
                writer.WritePropertyName("optional");
                if (optional is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    WriteResponse(writer, optional, wantsJson, hasOptional: false, optional: null);
                }
            }

            writer.WriteEndObject();
        }

        private async Task<HostResponse> SendWithRetryAsync(string url, JsonElement options, string method, bool retry, TimeSpan? timeoutCap)
        {
            try
            {
                HostResponse response = await SendAsync(url, options, method, timeoutCap);
                if (!retry || !RetryableStatuses.Contains(response.Status))
                {
                    return response;
                }

                await _runtime._delay(RetryDelay(response.RetryAfter), _token);
            }
            catch (HttpRequestException) when (retry)
            {
                await _runtime._delay(TimeSpan.FromSeconds(1), _token);
            }

            return await SendAsync(url, options, method, timeoutCap);
        }

        private static TimeSpan RetryDelay(string? retryAfter)
        {
            if (double.TryParse(retryAfter, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
                double.IsFinite(seconds) && seconds >= 0)
            {
                return TimeSpan.FromSeconds(Math.Min(seconds, 10));
            }

            return TimeSpan.FromSeconds(2);
        }

        // Follows up to five redirects whose target is a declared origin; any
        // other redirect is handed to the plugin as the 3xx response, so a
        // session cookie never travels to an undeclared host.
        private async Task<HostResponse> SendAsync(string url, JsonElement options, string method, TimeSpan? timeoutCap)
        {
            HostResponse response = await SendOnceAsync(url, options, method, timeoutCap);
            for (int redirects = 0; redirects < 5; redirects++)
            {
                if (response.Status is not (301 or 302 or 303 or 307 or 308) ||
                    !response.Headers.TryGetValue("location", out string? location) ||
                    !Uri.TryCreate(new Uri(response.Url), location, out Uri? target) ||
                    !IsAllowedOrigin(target))
                {
                    return response;
                }

                if (response.Status is (301 or 302 or 303) && method == "POST")
                {
                    method = "GET";
                }

                response = await SendOnceAsync(target.ToString(), options, method, timeoutCap);
            }

            return response;
        }

        private async Task<HostResponse> SendOnceAsync(string url, JsonElement options, string method, TimeSpan? timeoutCap)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            {
                throw new HostPolicyException("request URL is invalid");
            }

            if (!IsAllowedOrigin(uri))
            {
                throw new HostPolicyException($"origin '{uri.GetLeftPart(UriPartial.Authority)}' is not declared");
            }

            if (method is not ("GET" or "POST"))
            {
                throw new HostPolicyException("HTTP method is not allowed");
            }

            TimeSpan timeout = TimeSpan.FromSeconds(15);
            if (options.ValueKind == JsonValueKind.Object &&
                options.TryGetProperty("timeoutSeconds", out JsonElement timeoutValue) &&
                timeoutValue.ValueKind == JsonValueKind.Number)
            {
                double seconds = timeoutValue.GetDouble();
                if (!double.IsFinite(seconds) || seconds < 1 || seconds > 90)
                {
                    throw new HostPolicyException("timeoutSeconds must be a number from 1 through 90");
                }

                timeout = TimeSpan.FromSeconds(seconds);
            }

            if (timeoutCap is { } cap && cap < timeout)
            {
                timeout = cap;
            }

            using HttpRequestMessage request = new(method == "POST" ? HttpMethod.Post : HttpMethod.Get, uri);
            Dictionary<string, string> contentHeaders = new(StringComparer.OrdinalIgnoreCase);
            if (options.ValueKind == JsonValueKind.Object &&
                options.TryGetProperty("headers", out JsonElement headers) &&
                headers.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty header in headers.EnumerateObject())
                {
                    if (header.Value.ValueKind != JsonValueKind.String)
                    {
                        throw new HostPolicyException($"request header '{header.Name}' must be a string");
                    }

                    if (_definition.Auth is { } declaredAuth &&
                        string.Equals(header.Name, declaredAuth.Header, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new HostPolicyException("plugins may not override the auth header");
                    }

                    string value = header.Value.GetString()!;
                    if (header.Name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                    {
                        contentHeaders[header.Name] = value;
                    }
                    else
                    {
                        request.Headers.TryAddWithoutValidation(header.Name, value);
                    }
                }
            }

            if (!request.Headers.Contains("Accept"))
            {
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
            }

            if (!request.Headers.Contains("User-Agent"))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", "FluentAgentBar");
            }

            if (method == "POST")
            {
                request.Content = BuildBody(options);
                foreach ((string name, string value) in contentHeaders)
                {
                    request.Content.Headers.Remove(name);
                    request.Content.Headers.TryAddWithoutValidation(name, value);
                }
            }

            if (_definition.Auth is { } auth)
            {
                string? credential = _inputs.Secrets.TryGetValue(auth.Secret, out string? stored) && !string.IsNullOrWhiteSpace(stored)
                    ? stored.Trim()
                    : Environment.GetEnvironmentVariable(auth.Secret)?.Trim();
                if (string.IsNullOrEmpty(credential))
                {
                    throw new HostPolicyException("required auth secret is unavailable");
                }

                string value = auth.Type switch
                {
                    "bearer" => "Bearer " + credential,
                    "authorization-scheme" => $"{auth.Scheme} {credential}",
                    _ => credential
                };
                request.Headers.Remove(auth.Header);
                request.Headers.TryAddWithoutValidation(auth.Header, value);
            }

            if (options.ValueKind == JsonValueKind.Object &&
                options.TryGetProperty("cookieSession", out JsonElement session) &&
                session.ValueKind == JsonValueKind.String)
            {
                if (!_cookieSessions.TryGetValue(session.GetString()!, out string? cookie))
                {
                    throw new HostPolicyException("cookie session is unknown");
                }

                request.Headers.Remove("Cookie");
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(_token);
            attempt.CancelAfter(timeout);
            using HttpResponseMessage response = await _runtime._httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                attempt.Token);

            byte[] body = await ReadLimitedAsync(response, attempt.Token);
            Dictionary<string, string> responseHeaders = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, IEnumerable<string>> header in response.Headers.Concat(response.Content.Headers))
            {
                responseHeaders[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
            }

            return new HostResponse(
                (int)response.StatusCode,
                response.RequestMessage?.RequestUri?.ToString() ?? uri.ToString(),
                responseHeaders,
                Encoding.UTF8.GetString(body),
                response.Headers.RetryAfter?.Delta?.TotalSeconds.ToString(CultureInfo.InvariantCulture));
        }

        private static HttpContent BuildBody(JsonElement options)
        {
            if (options.TryGetProperty("form", out JsonElement form) && form.ValueKind == JsonValueKind.Object)
            {
                return new FormUrlEncodedContent(form.EnumerateObject()
                    .Select(field => new KeyValuePair<string, string>(field.Name, field.Value.GetString() ?? string.Empty)));
            }

            if (options.TryGetProperty("bodyJSON", out JsonElement json) && json.ValueKind == JsonValueKind.String)
            {
                return new StringContent(json.GetString()!, Encoding.UTF8, "application/json");
            }

            throw new HostPolicyException("POST JSON body is missing");
        }

        private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > ResponseSizeLimit)
                {
                    throw new HostPolicyException($"response exceeded the {ResponseSizeLimit}-byte limit");
                }
            }

            return buffer.ToArray();
        }

        private bool IsAllowedOrigin(Uri uri)
        {
            bool settingEndpointUnset = _definition.Endpoints.Any(endpoint =>
                endpoint.Setting is string key &&
                !(_inputs.Settings.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)));
            if (settingEndpointUnset &&
                uri.Scheme == Uri.UriSchemeHttps &&
                _definition.DefaultOrigins.Contains(uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()))
            {
                return true;
            }

            foreach (PluginEndpoint endpoint in _definition.Endpoints)
            {
                string? baseUrl = endpoint.Url;
                if (endpoint.Setting is string setting)
                {
                    baseUrl = _inputs.Settings.TryGetValue(setting, out string? configured) && !string.IsNullOrWhiteSpace(configured)
                        ? configured.Trim()
                        : null;
                }

                if (baseUrl is null || !Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? allowed))
                {
                    continue;
                }

                if (!SameOrigin(allowed, uri))
                {
                    continue;
                }

                if (uri.Scheme == Uri.UriSchemeHttps)
                {
                    return true;
                }

                if (uri.Scheme == Uri.UriSchemeHttp &&
                    endpoint.Policy != "https" &&
                    (uri.IsLoopback || (endpoint.Policy == "https-or-private-network-http" && IsPrivateHost(uri))))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool SameOrigin(Uri left, Uri right)
        {
            return string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                left.Port == right.Port;
        }

        private static bool IsPrivateHost(Uri uri)
        {
            if (!IPAddress.TryParse(uri.IdnHost, out IPAddress? address))
            {
                return uri.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
                    !uri.IdnHost.Contains('.');
            }

            byte[] bytes = address.GetAddressBytes();
            return address.AddressFamily == AddressFamily.InterNetwork
                ? bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168) ||
                    (bytes[0] == 169 && bytes[1] == 254)
                : address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        }
    }

    private sealed record HostResponse(
        int Status,
        string Url,
        IReadOnlyDictionary<string, string> Headers,
        string Body,
        string? RetryAfter);

    private sealed class HostPolicyException : Exception
    {
        public HostPolicyException(string message) : base(message)
        {
        }
    }

    private sealed class HostHttpStatusException : Exception
    {
        public HostHttpStatusException(int status) : base($"request returned HTTP {status}")
        {
            Status = status;
        }

        public int Status { get; }
    }

    private static string JsonSerializerString(Dictionary<string, object> values)
    {
        return System.Text.Json.JsonSerializer.Serialize(values);
    }

    internal static double Percent(double used, double limit)
    {
        if (!double.IsFinite(used) || !double.IsFinite(limit) || limit <= 0)
        {
            return 100;
        }

        return Math.Min(100, Math.Max(0, used / limit * 100));
    }

    internal static bool IsDetailLabel(string label)
    {
        return label.Length > 0 && label == label.Trim() && Encoding.UTF8.GetByteCount(label) <= 256;
    }

    internal static string CurrencySymbol(string currencyCode)
    {
        string code = currencyCode.Trim().ToUpperInvariant();
        return code switch
        {
            "USD" => "$",
            "EUR" => "€",
            "GBP" => "£",
            "JPY" => "¥",
            "CNY" => "CN¥",
            "INR" => "₹",
            "KRW" => "₩",
            "CAD" => "CA$",
            "AUD" => "A$",
            "BRL" => "R$",
            "HKD" => "HK$",
            "TWD" => "NT$",
            "MXN" => "MX$",
            "NZD" => "NZ$",
            _ => code + " "
        };
    }

    // en_US currency formatting as CodexBar's host does it.
    internal static string FormatCurrency(double value, string currencyCode)
    {
        string code = currencyCode.Trim().ToUpperInvariant();
        string symbol = code switch
        {
            "USD" => "$",
            "EUR" => "€",
            "GBP" => "£",
            "JPY" => "¥",
            "CNY" => "CN¥",
            "INR" => "₹",
            "KRW" => "₩",
            "CAD" => "CA$",
            "AUD" => "A$",
            "BRL" => "R$",
            "HKD" => "HK$",
            "TWD" => "NT$",
            "MXN" => "MX$",
            "NZD" => "NZ$",
            _ => code + " "
        };
        int digits = code is "JPY" or "KRW" ? 0 : 2;
        string amount = Math.Abs(value).ToString("N" + digits, CultureInfo.GetCultureInfo("en-US"));
        return (value < 0 || (value == 0 && double.IsNegative(value)) ? "-" : string.Empty) + symbol + amount;
    }

    internal static string LocalIanaTimeZone()
    {
        TimeZoneInfo local = TimeZoneInfo.Local;
        if (local.HasIanaId)
        {
            return local.Id;
        }

        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out string? iana) ? iana : "UTC";
    }

    private static TimeZoneInfo FindTimeZone(string id)
    {
        if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (TimeZoneNotFoundException) when (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out string? windowsId))
        {
            return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
        }
    }

    private double NextDailyReset(string timeZone, int hour)
    {
        TimeZoneInfo zone = FindTimeZone(timeZone);
        DateTimeOffset now = _clock();
        DateTime local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
        DateTime candidate = local.Date.AddHours(hour);
        if (candidate <= local)
        {
            candidate = candidate.AddDays(1);
        }

        DateTimeOffset reset = new(candidate, zone.GetUtcOffset(candidate));
        return reset.ToUnixTimeMilliseconds();
    }

    private static double AddMonths(double milliseconds, int months, string timeZone)
    {
        TimeZoneInfo zone = FindTimeZone(timeZone);
        DateTimeOffset instant = DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
        DateTime local = TimeZoneInfo.ConvertTime(instant, zone).DateTime.AddMonths(months);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUnixTimeMilliseconds();
    }
}
