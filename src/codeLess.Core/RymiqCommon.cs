using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;

namespace codeLess.Studio
{
    /// <summary>
    /// Public facts about the optional, signed-in Rymiq AI service (protocol: docs/RYMIQ_AI_PROTOCOL.md). codeLess is
    /// open source, so the client holds NO routing, pricing or plan logic and no secrets: it only knows the public base
    /// URL, the three tier ids and the wire format. Everything else comes from the server (<c>/me</c>). Strict C# 5.
    /// </summary>
    public static class RymiqEndpoints
    {
        public const string DefaultBaseUrl = "https://backend-savabot.savatarr.com"; // the API host; sign-in and billing pages live on rymiqai.savatarr.com
        /// <summary>Developer override of the base URL (e.g. http://127.0.0.1:5050). Wins over the setting.</summary>
        public const string BaseUrlEnvVar = "CODELESS_RYMIQ_URL";
        public const string VendorId = "rymiq";
        public const string VendorName = "Rymiq AI";
        /// <summary>Network Activity feature name used for account / completion traffic.</summary>
        public const string NetworkFeature = "Rymiq AI";
        public const string OfflineMessage = "Offline Mode is on — Rymiq AI is a cloud service, so codeLess did not contact it. Turn Offline Mode off (shield in the status bar, or Preferences) to sign in or use Rymiq AI. Local models (Ollama / LM Studio) keep working offline.";

        /// <summary>
        /// Effective base URL: <see cref="BaseUrlEnvVar"/>, then <see cref="IdePersistentSettings.RymiqBaseUrl"/>, then
        /// <see cref="DefaultBaseUrl"/>. Invalid values (not http(s), or plain http to a non-loopback host) are ignored.
        /// </summary>
        public static string ResolveBaseUrl(IdePersistentSettings settings)
        {
            string env = null;
            try { env = Environment.GetEnvironmentVariable(BaseUrlEnvVar); } catch { }
            string n = NormalizeBaseUrl(env);
            if (n != null) return n;
            if (settings != null)
            {
                n = NormalizeBaseUrl(settings.RymiqBaseUrl);
                if (n != null) return n;
            }
            return DefaultBaseUrl;
        }

        /// <summary>
        /// "https://host/" or "https://host/api/ide/v1" -> "https://host". Null when not usable: tokens are only ever sent
        /// over https, or over plain http to this machine (local development server).
        /// </summary>
        public static string NormalizeBaseUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            string s = url.Trim().TrimEnd('/');
            Uri u;
            if (!Uri.TryCreate(s, UriKind.Absolute, out u)) return null;
            if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return null;
            if (u.Scheme == Uri.UriSchemeHttp && !NetworkLedger.IsLoopbackHost(u.Host)) return null;
            if (!string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment)) return null;
            string[] suffixes = new string[] { "/api/ide/v1", "/api/ide" };
            for (int i = 0; i < suffixes.Length; i++)
            {
                if (s.EndsWith(suffixes[i], StringComparison.OrdinalIgnoreCase))
                {
                    s = s.Substring(0, s.Length - suffixes[i].Length).TrimEnd('/');
                    break;
                }
            }
            return s;
        }

        /// <summary>"https://host" -> "https://host/api/ide".</summary>
        public static string ApiBase(string baseUrl)
        {
            return (NormalizeBaseUrl(baseUrl) ?? DefaultBaseUrl) + "/api/ide";
        }

        /// <summary>OpenAI-compatible base used as the rymiq vendor's BaseUrl ("https://host/api/ide/v1").</summary>
        public static string VendorBaseUrl(string baseUrl)
        {
            return ApiBase(baseUrl) + "/v1";
        }

        /// <summary>Scheme check only: https, or http on loopback (dev). Server-supplied URLs must also pass <see cref="IsTrustedServerUrl"/>.</summary>
        public static bool IsSafeLoginUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return false;
            if (u.Scheme == Uri.UriSchemeHttps) return true;
            return u.Scheme == Uri.UriSchemeHttp && NetworkLedger.IsLoopbackHost(u.Host);
        }

        /// <summary>
        /// A login / billing / dashboard / upgrade URL sent by the server may only be opened when it points back to the
        /// configured service: https, and the host equals the base URL's host or is (a subdomain of) the base host's parent
        /// domain (base rymiqai.savatarr.com -> savatarr.com and *.savatarr.com). When the base itself is loopback (local
        /// development server), loopback URLs over http or https are allowed instead.
        /// </summary>
        public static bool IsTrustedServerUrl(string url, string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri u;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out u)) return false;
            if (!string.IsNullOrEmpty(u.UserInfo)) return false;
            Uri b;
            if (!Uri.TryCreate(NormalizeBaseUrl(baseUrl) ?? DefaultBaseUrl, UriKind.Absolute, out b)) return false;
            string host = (u.Host ?? "").Trim('.').ToLowerInvariant();
            string baseHost = (b.Host ?? "").Trim('.').ToLowerInvariant();
            if (host.Length == 0 || baseHost.Length == 0) return false;
            if (NetworkLedger.IsLoopbackHost(baseHost))
            {
                return (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && NetworkLedger.IsLoopbackHost(host);
            }
            if (u.Scheme != Uri.UriSchemeHttps) return false;
            if (host == baseHost) return true;
            if (b.HostNameType != UriHostNameType.Dns) return false; // IP literal base: exact host only
            string parent = ParentDomain(baseHost);
            return host == parent || host.EndsWith("." + parent, StringComparison.Ordinal);
        }

        /// <summary>"rymiqai.savatarr.com" -> "savatarr.com"; two-label hosts ("example.com") are their own parent.</summary>
        internal static string ParentDomain(string host)
        {
            string h = (host ?? "").Trim('.').ToLowerInvariant();
            string[] labels = h.Split('.');
            if (labels.Length < 3) return h;
            return h.Substring(labels[0].Length + 1);
        }

        /// <summary>Opens a validated login / billing URL in the default browser (https, or loopback http for dev).</summary>
        public static void OpenUrlInBrowser(string url)
        {
            if (!IsSafeLoginUrl(url)) return;
            string u = url.Trim();
            if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                UpdateChecker.OpenInBrowser(u);
                return;
            }
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(u);
                    psi.UseShellExecute = true;
                    System.Diagnostics.Process.Start(psi);
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                    System.Diagnostics.Process.Start("open", "\"" + u.Replace("\"", "") + "\"");
                else
                    System.Diagnostics.Process.Start("xdg-open", "\"" + u.Replace("\"", "") + "\"");
            }
            catch { }
        }

        private static string clientVersion;

        /// <summary>codeLess version ("3.5.2").</summary>
        public static string ClientVersion
        {
            get
            {
                if (clientVersion == null)
                {
                    string v = "0.0.0";
                    try
                    {
                        Version ver = typeof(RymiqEndpoints).Assembly.GetName().Version;
                        if (ver != null) v = ver.Major + "." + ver.Minor + "." + Math.Max(0, ver.Build);
                    }
                    catch { }
                    clientVersion = v;
                }
                return clientVersion;
            }
        }

        /// <summary>"macos-arm64", "windows-x64", "linux-x64", ...</summary>
        public static string ClientPlatform
        {
            get
            {
                string os = "linux";
                try
                {
                    if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) os = "windows";
                    else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) os = "macos";
                }
                catch { }
                string arch = "x64";
                try
                {
                    Architecture a = RuntimeInformation.OSArchitecture;
                    if (a == Architecture.Arm64) arch = "arm64";
                    else if (a == Architecture.X86) arch = "x86";
                    else if (a == Architecture.Arm) arch = "arm";
                }
                catch { }
                return os + "-" + arch;
            }
        }

        /// <summary>Value of the User-Agent and X-Rymiq-Client headers: "codeLess/3.5.2 (macos-arm64)".</summary>
        public static string ClientHeader
        {
            get { return "codeLess/" + ClientVersion + " (" + ClientPlatform + ")"; }
        }

        /// <summary>Default device name shown in the browser when approving a sign-in.</summary>
        public static string DefaultDeviceName()
        {
            try
            {
                string n = Environment.MachineName;
                if (!string.IsNullOrWhiteSpace(n)) return n.Length > 64 ? n.Substring(0, 64) : n;
            }
            catch { }
            return "codeLess";
        }
    }

    /// <summary>
    /// The three tier ids the client may send. Labels / descriptions / availability come from the server's <c>/me</c>
    /// (<see cref="RymiqAccountService.GetModels"/>); <see cref="FallbackLabel"/> is only used when /me is unavailable.
    /// </summary>
    public static class RymiqModels
    {
        public const string Economy = "economy";
        public const string Balanced = "balanced";
        public const string HighThinking = "high-thinking";

        public static string[] TierIds
        {
            get { return new string[] { Economy, Balanced, HighThinking }; }
        }

        public static bool IsTier(string id)
        {
            return id == Economy || id == Balanced || id == HighThinking;
        }

        /// <summary>Unknown / empty ids map to <see cref="Balanced"/> (the server re-validates anyway).</summary>
        public static string NormalizeTier(string id)
        {
            string s = (id ?? "").Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
            if (IsTier(s)) return s;
            return Balanced;
        }

        /// <summary>Minimal fallback label for when /me has not been fetched.</summary>
        public static string FallbackLabel(string id)
        {
            switch (NormalizeTier(id))
            {
                case Economy: return "Economy";
                case HighThinking: return "High Thinking";
                default: return "Balanced";
            }
        }

        /// <summary>Label for a tier: from <paramref name="account"/>'s /me when known, else the fallback.</summary>
        public static string GetDisplayLabel(string id, RymiqAccountService account)
        {
            if (account != null)
            {
                string l = account.GetModelLabel(id);
                if (!string.IsNullOrEmpty(l)) return l;
            }
            return FallbackLabel(id);
        }

        /// <summary>Model badge text for a vendor ("High Thinking" for rymiq tiers, the raw model id otherwise).</summary>
        public static string GetModelBadge(ByokVendor vendor, RymiqAccountService account)
        {
            if (vendor == null) return "";
            if (vendor.Id == RymiqEndpoints.VendorId) return GetDisplayLabel(vendor.SelectedModel, account);
            return vendor.SelectedModel ?? "";
        }
    }

    /// <summary>
    /// Value of the X-Rymiq-Feature header. Wrap a one-shot call in <c>using (RymiqFeature.Use(RymiqFeature.CommitMessage))</c>
    /// (the value flows across awaits and into Task.Run). Agent turns pick it automatically from their mode.
    /// </summary>
    public static class RymiqFeature
    {
        public const string Chat = "chat";
        public const string Agent = "agent";
        public const string InlineEdit = "inline_edit";
        public const string CommitMessage = "commit_message";
        public const string Other = "other";

        private static readonly AsyncLocal<string> current = new AsyncLocal<string>();

        /// <summary>The feature set by the innermost <see cref="Use"/> scope on this async flow (null when none).</summary>
        public static string Current
        {
            get { return current.Value; }
        }

        public static bool IsValid(string feature)
        {
            return feature == Chat || feature == Agent || feature == InlineEdit || feature == CommitMessage || feature == Other;
        }

        public static IDisposable Use(string feature)
        {
            return new Scope(IsValid(feature) ? feature : Other);
        }

        /// <summary>Feature for an agent-loop mode ("ctrl_k" -> inline_edit, "ask" -> chat, other modes -> agent).</summary>
        public static string ForAgentMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == "ctrl_k") return InlineEdit;
            if (m == "ask" || m == "chat") return Chat;
            return Agent;
        }

        private sealed class Scope : IDisposable
        {
            private readonly string previous;
            private bool disposed;

            public Scope(string feature)
            {
                previous = current.Value;
                current.Value = feature;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                current.Value = previous;
            }
        }
    }

    /// <summary>
    /// A Rymiq AI failure with a user-facing <see cref="Exception.Message"/> (protocol §4). Never retried blindly:
    /// see <see cref="IsRetryable"/> / <see cref="RetryAfterMs"/> (used by <see cref="ApiRetryHandler"/>).
    /// </summary>
    public class RymiqApiException : Exception
    {
        /// <summary>HTTP status (0 = transport failure / not sent).</summary>
        public int Status;
        /// <summary>Server error code ("quota_exceeded", "session_revoked", ...) or a client code ("not_signed_in", "network_error").</summary>
        public string Code = "";
        public string ServerMessage = "";
        public string UpgradeUrl = "";
        public string FallbackModel = "";
        /// <summary>Retry-After in milliseconds (-1 = none).</summary>
        public int RetryAfterMs = -1;
        /// <summary>When a limit resets (fair_use_limit "resets_at"), as sent ("" when none).</summary>
        public string ResetsAt = "";
        /// <summary><see cref="ResetsAt"/> parsed (UTC), null when absent or unparseable.</summary>
        public DateTime? ResetsAtUtc;

        public RymiqApiException(string message) : base(message) { }
        public RymiqApiException(string message, Exception inner) : base(message, inner) { }

        /// <summary>401 invalid_token / token_expired: refresh the access token once and retry once.</summary>
        public bool IsTokenRejected
        {
            get { return Status == 401 && (Code == "invalid_token" || Code == "token_expired" || string.IsNullOrEmpty(Code)); }
        }

        /// <summary>429 fair_use_limit: today's fair-use cap; never retried automatically (resets at <see cref="ResetsAtUtc"/>).</summary>
        public bool IsFairUseLimit
        {
            get { return Code == "fair_use_limit"; }
        }

        /// <summary>401 session_revoked / session_expired: tokens are dropped; the user must sign in again.</summary>
        public bool IsSessionEnded
        {
            get { return Code == "session_revoked" || Code == "session_expired"; }
        }

        /// <summary>True when the server answered with a JSON error body carrying a code (not a proxy / captive-portal page).</summary>
        public bool HasServerCode
        {
            get { return !string.IsNullOrEmpty(Code) && Status > 0; }
        }

        public bool IsRetryable
        {
            get
            {
                // fair_use_limit: a daily cap - retrying within the same request is pointless.
                if (Status == 429) return Code != "fair_use_limit";
                if (Status == 500 || Status == 502 || Status == 504) return true; // incl. "internal" (transient server error)
                if (Code == "internal" || Code == "server_error") return true;
                if (Status == 503) return Code != "tier_disabled" && Code != "gateway_disabled" && Code != "not_configured";
                return false;
            }
        }

        /// <summary>Shown when the session was revoked (web logout, password change, removed from the team, theft detection).</summary>
        public const string SessionRevokedMessage = "Signed out of Rymiq AI because your password or session changed on the web. Sign in to Rymiq AI again.";

        public static RymiqApiException NotSignedIn()
        {
            RymiqApiException e = new RymiqApiException("Rymiq AI: you are signed out. Sign in to Rymiq AI (AI provider settings) or choose another provider.");
            e.Code = "not_signed_in";
            return e;
        }

        public static RymiqApiException Network(string host, string detail, Exception inner)
        {
            RymiqApiException e = new RymiqApiException("Couldn't reach Rymiq AI (" + (host ?? "server") + "): " +
                (string.IsNullOrEmpty(detail) ? "network error" : detail) + ". Check your connection and try again.", inner);
            e.Code = "network_error";
            return e;
        }

        /// <summary>Builds the exception for an HTTP error response (body <c>{"error":{code,message,upgrade_url,fallback_model}}</c>).
        /// The upgrade URL is only kept when it is https (no server context: see the overload taking the base URL).</summary>
        public static RymiqApiException FromHttp(int status, string body, string retryAfterHeader)
        {
            return FromHttp(status, body, retryAfterHeader, null);
        }

        /// <summary>As <see cref="FromHttp(int,string,string)"/>; with <paramref name="baseUrl"/> the upgrade URL must also
        /// point back to that service (<see cref="RymiqEndpoints.IsTrustedServerUrl"/>).</summary>
        public static RymiqApiException FromHttp(int status, string body, string retryAfterHeader, string baseUrl)
        {
            string code = "", message = "", upgrade = "", fallback = "", resets = "";
            Dictionary<string, object> root = RymiqJson.Parse(body);
            if (root != null)
            {
                Dictionary<string, object> err = RymiqJson.GetDict(root, "error");
                if (err != null)
                {
                    code = RymiqJson.GetString(err, "code");
                    message = RymiqJson.GetString(err, "message");
                    upgrade = RymiqJson.GetString(err, "upgrade_url");
                    fallback = RymiqJson.GetString(err, "fallback_model");
                    resets = RymiqJson.GetString(err, "resets_at");
                }
                else
                {
                    // /auth/poll style {"status": "..."} or a string "error"
                    code = RymiqJson.GetString(root, "status");
                    if (string.IsNullOrEmpty(code)) code = RymiqJson.GetString(root, "error");
                    message = RymiqJson.GetString(root, "message");
                }
                if (string.IsNullOrEmpty(upgrade)) upgrade = RymiqJson.GetString(root, "upgrade_url");
                if (string.IsNullOrEmpty(fallback)) fallback = RymiqJson.GetString(root, "fallback_model");
                if (string.IsNullOrEmpty(resets)) resets = RymiqJson.GetString(root, "resets_at");
            }
            if (!RymiqEndpoints.IsSafeLoginUrl(upgrade) || (baseUrl != null && !RymiqEndpoints.IsTrustedServerUrl(upgrade, baseUrl))) upgrade = "";
            int retryMs = ParseRetryAfterMs(retryAfterHeader);
            DateTime? resetsUtc = ParseUtc(resets);
            RymiqApiException e = new RymiqApiException(BuildUserMessage(status, code, message, upgrade, fallback, retryMs, resetsUtc));
            e.Status = status;
            e.Code = code ?? "";
            e.ServerMessage = message ?? "";
            e.UpgradeUrl = upgrade ?? "";
            e.FallbackModel = fallback ?? "";
            e.RetryAfterMs = retryMs;
            e.ResetsAt = resets ?? "";
            e.ResetsAtUtc = resetsUtc;
            return e;
        }

        /// <summary>An ISO-8601 timestamp as UTC, or null.</summary>
        public static DateTime? ParseUtc(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return null;
            DateTime dt;
            if (DateTime.TryParse(iso.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            return null;
        }

        /// <summary>"05:30" (local time today) or "Dec 7, 05:30" (another day).</summary>
        public static string FormatLocalTime(DateTime utc)
        {
            DateTime local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();
            if (local.Date == DateTime.Now.Date) return local.ToString("HH:mm", CultureInfo.InvariantCulture);
            return local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture);
        }

        public static int ParseRetryAfterMs(string header)
        {
            if (string.IsNullOrWhiteSpace(header)) return -1;
            int s;
            if (int.TryParse(header.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out s)) return Math.Max(0, Math.Min(s, 300)) * 1000;
            DateTime dt;
            if (DateTime.TryParse(header.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
            {
                double ms = (dt - DateTime.UtcNow).TotalMilliseconds;
                return ms > 0 ? (int)Math.Min(ms, 300000) : 0;
            }
            return -1;
        }

        /// <summary>Error codes the client has specific wording for (protocol §4). Other codes show the server's message as sent.</summary>
        public static bool IsKnownCode(string code)
        {
            switch (code ?? "")
            {
                case "invalid_token":
                case "token_expired":
                case "session_revoked":
                case "session_expired":
                case "quota_exceeded":
                case "tier_not_in_plan":
                case "account_suspended":
                case "prompt_too_large":
                case "rate_limited":
                case "too_many_streams":
                case "upstream_error":
                case "tier_disabled":
                case "gateway_disabled":
                case "not_configured":
                case "fair_use_limit":
                case "internal":
                case "server_error":
                case "invalid_request":
                case "invalid_model":
                    return true;
                default:
                    return false;
            }
        }

        public static string BuildUserMessage(int status, string code, string serverMessage, string upgradeUrl, string fallbackModel, int retryAfterMs)
        {
            return BuildUserMessage(status, code, serverMessage, upgradeUrl, fallbackModel, retryAfterMs, null);
        }

        public static string BuildUserMessage(int status, string code, string serverMessage, string upgradeUrl, string fallbackModel, int retryAfterMs, DateTime? resetsAtUtc)
        {
            string msg = string.IsNullOrWhiteSpace(serverMessage) ? "" : serverMessage.Trim();
            string upgrade = string.IsNullOrEmpty(upgradeUrl) ? "" : " Upgrade or manage your plan: " + upgradeUrl;
            string c = code ?? "";
            string switchHint = RymiqModels.IsTier(fallbackModel)
                ? " Switch the model to " + RymiqModels.FallbackLabel(fallbackModel) + " to keep going." : "";
            if (c == "fair_use_limit")
            {
                string m = "Rymiq AI: " + (string.IsNullOrEmpty(msg) ? "you have reached today's fair-use limit for this tier." : msg);
                if (!m.EndsWith(".", StringComparison.Ordinal)) m += ".";
                if (resetsAtUtc.HasValue) m += " It resets at " + FormatLocalTime(resetsAtUtc.Value) + ".";
                return m + switchHint + upgrade;
            }
            if (status == 500 || c == "internal" || c == "server_error")
                return "Rymiq AI had an internal error" + (string.IsNullOrEmpty(msg) ? "." : ": " + msg) + " Try again in a moment.";
            if (status == 400 && (c == "invalid_request" || c == "invalid_model"))
                return "Rymiq AI rejected the request as invalid" + (string.IsNullOrEmpty(msg) ? "." : ": " + msg);
            // New / unknown server codes: the server's own text, unchanged (the client has no better wording for them).
            if (c.Length > 0 && msg.Length > 0 && !IsKnownCode(c) && status != 401)
                return "Rymiq AI: " + msg + upgrade +
                       (status == 429 && retryAfterMs > 0 ? " Try again in " + Math.Max(1, (retryAfterMs + 999) / 1000) + " s." : "");
            if (status == 401 && c == "session_revoked")
                return SessionRevokedMessage;
            if (status == 401 && c == "session_expired")
                return "Rymiq AI: your session has expired. Sign in to Rymiq AI again.";
            if (status == 401)
                return "Rymiq AI rejected the sign-in token" + (string.IsNullOrEmpty(msg) ? "" : " (" + msg + ")") + ". Sign in to Rymiq AI again if this keeps happening.";
            if (status == 402)
            {
                string s = "Rymiq AI: " + (string.IsNullOrEmpty(msg) ? "you have used this period's quota for this tier." : msg);
                return s + switchHint + upgrade;
            }
            if (status == 403 && c == "tier_not_in_plan")
                return "Rymiq AI: " + (string.IsNullOrEmpty(msg) ? "this tier is not included in your plan." : msg) + " Choose another tier." + upgrade;
            if (status == 403 && c == "account_suspended")
                return "Rymiq AI: " + (string.IsNullOrEmpty(msg) ? "your account is suspended." : msg) + " Contact Rymiq AI support.";
            if (status == 403)
                return "Rymiq AI refused the request" + (string.IsNullOrEmpty(msg) ? "." : ": " + msg) + upgrade;
            if (status == 413)
                return "Rymiq AI: " + (string.IsNullOrEmpty(msg) ? "the request is larger than your plan allows." : msg) +
                       " Remove some context or attachments, or start a new chat." + upgrade;
            if (status == 429)
                return "Rymiq AI is rate limiting requests" + (string.IsNullOrEmpty(msg) ? "" : " (" + msg + ")") +
                       (retryAfterMs > 0 ? ". Try again in " + Math.Max(1, (retryAfterMs + 999) / 1000) + " s." : ". Try again shortly.");
            if (status == 503)
                return "Rymiq AI is temporarily unavailable" + (string.IsNullOrEmpty(msg) ? (string.IsNullOrEmpty(c) ? "." : " (" + c + ").") : ": " + msg) +
                       " Try again later or use another provider.";
            if (status == 502)
                return "Rymiq AI: the model provider failed" + (string.IsNullOrEmpty(msg) ? "." : ": " + msg) + " Try again.";
            return "Rymiq AI request failed (HTTP " + status + ")" + (string.IsNullOrEmpty(msg) ? (string.IsNullOrEmpty(c) ? "." : ": " + c) : ": " + msg) + upgrade;
        }
    }

    /// <summary>Cutting text windows without splitting a UTF-16 surrogate pair. Strict C# 5.</summary>
    public static class RymiqText
    {
        /// <summary>The last (at most) <paramref name="max"/> chars; drops a dangling low surrogate at the cut.</summary>
        public static string SafeTail(string s, int max)
        {
            if (s == null) return "";
            if (max <= 0) return "";
            if (s.Length <= max) return s;
            int start = s.Length - max;
            if (char.IsLowSurrogate(s[start])) start++;
            return s.Substring(start);
        }

        /// <summary>The first (at most) <paramref name="max"/> chars; drops a dangling high surrogate at the cut.</summary>
        public static string SafeHead(string s, int max)
        {
            if (s == null) return "";
            if (max <= 0) return "";
            if (s.Length <= max) return s;
            int len = max;
            if (char.IsHighSurrogate(s[len - 1])) len--;
            return s.Substring(0, len);
        }
    }

    /// <summary>Tolerant accessors over JavaScriptSerializer output (works with the net48 serializer and the JsonCompat shim).</summary>
    public static class RymiqJson
    {
        public static Dictionary<string, object> Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                ser.MaxJsonLength = int.MaxValue;
                return ser.DeserializeObject(json) as Dictionary<string, object>;
            }
            catch { return null; }
        }

        public static string Serialize(object o)
        {
            JavaScriptSerializer ser = new JavaScriptSerializer();
            ser.MaxJsonLength = int.MaxValue;
            return ser.Serialize(o);
        }

        public static object Get(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || key == null || !d.TryGetValue(key, out v)) return null;
            return v;
        }

        public static string GetString(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            if (v == null) return "";
            if (v is string) return (string)v;
            if (v is bool) return ((bool)v) ? "true" : "false";
            if (v is IDictionary || (v is IEnumerable && !(v is string))) return "";
            return Convert.ToString(v, CultureInfo.InvariantCulture);
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            return Get(d, key) as Dictionary<string, object>;
        }

        public static List<object> GetList(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            List<object> list = new List<object>();
            if (v == null || v is string || v is IDictionary) return list;
            IEnumerable e = v as IEnumerable;
            if (e == null) return list;
            foreach (object o in e) list.Add(o);
            return list;
        }

        /// <summary>Number or null (JSON null / missing / not a number).</summary>
        public static long? GetLong(Dictionary<string, object> d, string key)
        {
            object v = Get(d, key);
            if (v == null || v is bool || v is IDictionary) return null;
            if (v is string)
            {
                long p;
                if (long.TryParse((string)v, NumberStyles.Integer, CultureInfo.InvariantCulture, out p)) return p;
                return null;
            }
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        public static long GetLong(Dictionary<string, object> d, string key, long fallback)
        {
            long? v = GetLong(d, key);
            return v.HasValue ? v.Value : fallback;
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v = Get(d, key);
            if (v is bool) return (bool)v;
            if (v is string)
            {
                bool b;
                if (bool.TryParse((string)v, out b)) return b;
            }
            return fallback;
        }
    }
}
