using CommonPluginsShared;
using CommonPluginsShared.Extensions;
using FuzzySharp;
using HowLongToBeat.Models;
using HowLongToBeat.Models.Api;
using HowLongToBeat.Models.Enumerations;
using HowLongToBeat.Views;
using HowLongToBeat;
using Playnite.SDK;
using Playnite.SDK.Data;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using CommonPluginsShared.Utilities;

namespace HowLongToBeat.Services
{
    /// <summary>
    /// Outcome of looking up an existing user submission on HowLongToBeat.
    /// </summary>
    public enum HltbSubmissionLookupStatus
    {
        /// <summary>An existing submission entry was found on the user's HLTB profile.</summary>
        Found,
        /// <summary>The user's HLTB list was fetched successfully, and no matching entry exists.</summary>
        NotFound,
        /// <summary>The user's HLTB list could not be fetched or parsed; submission must abort to avoid duplicates.</summary>
        Failed
    }

    /// <summary>
    /// Tri-state result for resolving an existing HowLongToBeat submission ID.
    /// </summary>
    public sealed class HltbSubmissionLookupResult
    {
        /// <summary>Lookup outcome status.</summary>
        public HltbSubmissionLookupStatus Status { get; set; }

        /// <summary>Existing submission ID when <see cref="Status"/> is <see cref="HltbSubmissionLookupStatus.Found"/>.</summary>
        public string SubmissionId { get; set; }

        /// <summary>Indicates whether the lookup failed because of an anti-bot Client Challenge.</summary>
        public bool IsClientChallenge { get; set; }
    }

    public partial class HowLongToBeatApi : ObservableObject, IDisposable
    {
        private static ILogger Logger => LogManager.GetLogger();

        private static HowLongToBeatDatabase PluginDatabase => HowLongToBeat.PluginDatabase;

        private string SafeStr(string s)
        {
            try
            {
                if (s == null)
                {
                    return string.Empty;
                }

                s = s.Replace("\r", " ").Replace("\n", " ");
                return s.Length > 120 ? s.Substring(0, 120) + "..." : s;
            }
            catch
            {
                return string.Empty;
            }
        }

        private DateTime lastLoginCheckUtc = DateTime.MinValue;
        private bool? lastLoginCheckResult = null;

        #region Submit session cookies

        /// <summary>
        /// Logs cookie diagnostics when verbose logging is enabled (counts, domains, session cookies, names).
        /// </summary>
        /// <param name="context">Caller context label used in log messages.</param>
        /// <param name="cookies">Cookie list to summarize.</param>
        private void LogCookieSummary(string context, List<HttpCookie> cookies)
        {
            try
            {
                if (!Common.IsVerboseLoggingEffective)
                {
                    return;
                }

                cookies = cookies ?? new List<HttpCookie>();
                var domains = cookies.Select(c => c?.Domain ?? string.Empty).Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                int expiredCount = 0;
                DateTime? minExpiry = null;
                DateTime? maxExpiry = null;
                foreach (var c in cookies)
                {
                    if (c?.Expires is DateTime dt)
                    {
                        if (dt <= DateTime.Now)
                        {
                            expiredCount++;
                        }

                        if (minExpiry == null || dt < minExpiry) minExpiry = dt;
                        if (maxExpiry == null || dt > maxExpiry) maxExpiry = dt;
                    }
                }

                Common.LogDebug($"HLTB Auth: {context} cookies={cookies.Count} expired={expiredCount} domains=[{string.Join(",", domains)}] minExp={(minExpiry?.ToString("o") ?? "<none>")} maxExp={(maxExpiry?.ToString("o") ?? "<none>")}");

                string[] sessionCookieNames = { "hltb_alive", "hltb_online", "hltb_view_list" };
                var sessionStates = new List<string>();
                foreach (string cookieName in sessionCookieNames)
                {
                    // Reading HLTB session cookies from the stored container for auth diagnostics only (not setting cookies).
                    HttpCookie sessionCookie = cookies.FirstOrDefault(c => string.Equals(c?.Name, cookieName, StringComparison.OrdinalIgnoreCase)); // nosemgrep: csharp.lang.audit.cookies.missing-httponly.missing-httponly, csharp.lang.audit.cookies.missing-secure.missing-secure
                    if (sessionCookie == null)
                    {
                        sessionStates.Add(cookieName + "=missing");
                    }
                    else if (sessionCookie.Expires is DateTime expiry && expiry <= DateTime.Now)
                    {
                        sessionStates.Add(cookieName + "=expired");
                    }
                    else
                    {
                        sessionStates.Add(cookieName + "=present");
                    }
                }

                Common.LogDebug($"HLTB Auth: {context} sessionCookies=[{string.Join(", ", sessionStates)}]");

                string cookieNames = string.Join(", ", cookies.Select(c => c?.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                Common.LogDebug($"HLTB Auth: {context} cookieNames=[{cookieNames}]");
            }
            catch { }
        }

        /// <summary>
        /// HowLongToBeat session cookie names injected into a WebView before navigation.
        /// Tracking and consent cookies are excluded to avoid slow SetCookies calls.
        /// </summary>
        private static readonly string[] HltbSessionCookieNames = { "hltb_alive", "hltb_online", "hltb_view_list" };

        /// <summary>
        /// Returns session cookies suitable for WebView injection before navigation.
        /// </summary>
        private static List<HttpCookie> FilterSessionCookiesForInjection(List<HttpCookie> cookies)
        {
            if (cookies == null || cookies.Count == 0)
            {
                return new List<HttpCookie>();
            }

            return cookies
                .Where(c => c != null && HltbSessionCookieNames.Any(n => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        /// <summary>
        /// Returns whether the cookie list contains the HowLongToBeat session cookie required for profile updates.
        /// </summary>
        /// <param name="cookies">Cookie list to inspect.</param>
        /// <returns><c>true</c> when the <c>hltb_alive</c> cookie is present.</returns>
        private static bool HasHltbSessionCookies(List<HttpCookie> cookies)
        {
            return cookies != null && cookies.Any(c => string.Equals(c?.Name, "hltb_alive", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Post-navigation delay used when refreshing HowLongToBeat session cookies before submit.
        /// </summary>
        private const int SubmitSessionCookieRefreshWaitMs = 400;

        /// <summary>
        /// Builds the minimal list of HowLongToBeat URLs to visit before reading session cookies.
        /// </summary>
        /// <param name="submissionId">User submission id. When greater than zero, the edit page is visited first.</param>
        /// <returns>Ordered URLs to load in the WebView.</returns>
        private List<string> GetSessionCookieRefreshUrls(int submissionId)
        {
            List<string> urls = new List<string>();

            if (submissionId > 0)
            {
                urls.Add(string.Format(UrlPostDataEdit, submissionId));
            }

            string userLogin = UserLogin;
            if (userLogin.IsNullOrEmpty() && PluginDatabase?.PluginSettings != null)
            {
                userLogin = PluginDatabase.PluginSettings.UserLogin;
            }

            if (!userLogin.IsNullOrEmpty())
            {
                urls.Add(UrlBase + "/user/" + userLogin);
            }

            if (urls.Count == 0)
            {
                urls.Add(UrlBase);
            }

            return urls;
        }

        /// <summary>
        /// Visits HowLongToBeat pages in a WebView to refresh session cookies (<c>hltb_alive</c>, <c>hltb_online</c>).
        /// Persisted cookies are updated when extraction succeeds.
        /// Must run on the UI thread.
        /// </summary>
        /// <param name="submissionId">User submission id passed to <see cref="GetSessionCookieRefreshUrls"/>.</param>
        /// <returns>Refreshed cookies ready for API calls.</returns>
        private List<HttpCookie> RefreshSubmitSessionCookies(int submissionId)
        {
            List<string> urls = GetSessionCookieRefreshUrls(submissionId);
            List<HttpCookie> sessionCookies = FilterSessionCookiesForInjection(CookiesTools.GetStoredCookies());
            Logger.Info($"HLTB Auth: RefreshSubmitSessionCookies injecting {sessionCookies.Count} session cookie(s)");
            Common.LogDebug($"RefreshSubmitSessionCookies: urls=[{string.Join(", ", urls)}] injectCount={sessionCookies.Count}");

            List<HttpCookie> cookies = CookiesTools.GetNewWebCookies(urls, false, null, SubmitSessionCookieRefreshWaitMs, sessionCookies);
            if (cookies != null && cookies.Count > 0)
            {
                CookiesTools.SetStoredCookies(cookies);
                LogCookieSummary("RefreshSubmitSessionCookies", cookies);
                return cookies;
            }

            cookies = CookiesTools.GetStoredCookies();
            LogCookieSummary("RefreshSubmitSessionCookies fallback", cookies);
            return cookies ?? new List<HttpCookie>();
        }

        /// <summary>
        /// Returns cookies for profile submission, refreshing the session only when <c>hltb_alive</c> is missing.
        /// When a refresh is required, a global progress dialog is shown while the WebView runs on the UI thread.
        /// </summary>
        /// <param name="submissionId">User submission id used to build refresh URLs.</param>
        /// <returns>Cookie list to send with the submit request.</returns>
        private async Task<List<HttpCookie>> GetCookiesForSubmitAsync(int submissionId)
        {
            List<HttpCookie> stored = CookiesTools.GetStoredCookies();
            if (HasHltbSessionCookies(stored))
            {
                Common.LogDebug("GetCookiesForSubmit: using stored session cookies");
                return stored;
            }

            TaskCompletionSource<List<HttpCookie>> refreshCompleted = new TaskCompletionSource<List<HttpCookie>>();

            try
            {
                GlobalProgressOptions progressOptions = new GlobalProgressOptions(
                    PluginDatabase.PluginName + " - " + ResourceProvider.GetString("LOCHowLongToBeatRefreshSessionCookies"))
                {
                    Cancelable = false,
                    IsIndeterminate = true
                };

                _ = API.Instance.Dialogs.ActivateGlobalProgress(async (GlobalProgressActionArgs args) =>
                {
                    try
                    {
                        args.Text = ResourceProvider.GetString("LOCHowLongToBeatRefreshSessionCookies");
                        List<HttpCookie> cookies = await Task.Run(() =>
                        {
                            if (Application.Current?.Dispatcher != null)
                            {
                                return Application.Current.Dispatcher.Invoke(() => RefreshSubmitSessionCookies(submissionId));
                            }

                            return RefreshSubmitSessionCookies(submissionId);
                        }).ConfigureAwait(false);

                        refreshCompleted.TrySetResult(cookies);
                    }
                    catch (Exception ex)
                    {
                        refreshCompleted.TrySetException(ex);
                    }
                }, progressOptions);

                return await refreshCompleted.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                return CookiesTools.GetStoredCookies();
            }
        }

        #endregion

        private void FireAndForget(Task task, string context)
        {
            // Delegate to centralized helper to avoid duplication with HowLongToBeatDatabase
            try
            {
                TaskHelpers.FireAndForget(task, context, LogManager.GetLogger());
            }
            catch { }
        }

        /// <summary>
        /// Adjusts a semaphore to match a target limit by releasing extra permits or consuming existing permits.
        /// The helper reads and writes the shared current limit via the provided delegates under the provided syncLock
        /// to avoid races where callers supply stale snapshots. The method returns once adjustments are applied.
        /// </summary>
        private async Task AdjustSemaphoreLimit(
            SemaphoreSlim semaphore,
            Func<int> getCurrentLimit,
            Action<int> setCurrentLimit,
            int targetLimit,
            object syncLock,
            string context = null,
            CancellationToken cancellationToken = default)
        {
            if (semaphore == null) return;

            try
            {
                int pendingConsume = 0;

                targetLimit = Math.Max(0, Math.Min(SemaphoreUpperBound, targetLimit));

                // Compute difference under lock and handle immediate increases (release permits)
                if (syncLock == null)
                {
                    try { Logger.Warn("HLTB: AdjustSemaphoreLimit called with null syncLock; using internal lock"); } catch { }
                    syncLock = new object();
                }

                int current = getCurrentLimit();
                int diff;
                lock (syncLock)
                {
                    current = getCurrentLimit();
                    diff = targetLimit - current;
                    if (diff > 0)
                    {
                        bool released = false;
                        try
                        {
                            semaphore.Release(diff);
                            released = true;
                        }
                        catch (Exception ex)
                        {
                            try { Logger.Warn(ex, $"HLTB: AdjustSemaphoreLimit failed to release {diff} permits (currentLimit={current}) ({context})"); } catch { }
                        }

                        try
                        {
                            if (released)
                            {
                                try { setCurrentLimit(targetLimit); } catch { }
                            }
                        }
                        catch { }

                        if (released) return;
                    }

                    if (diff < 0)
                    {
                        pendingConsume = -diff; // how many permits we need to consume to lower the available count
                    }
                }

                if (pendingConsume > 0)
                {
                    // Try to consume up to pendingConsume permits with short, bounded waits so no orphaned tasks remain.
                    int consumed = 0;
                    TimeSpan tryWait = TimeSpan.FromMilliseconds(200);

                    for (int i = 0; i < pendingConsume; i++)
                    {
                        try
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                break;
                            }
                            bool got = await semaphore.WaitAsync(tryWait, cancellationToken).ConfigureAwait(false);
                            if (!got)
                            {
                                break; // timed out acquiring next permit; stop trying
                            }

                            consumed++;
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch
                        {
                            break;
                        }
                    }

                    // Update the shared currentLimit under lock based on how many permits we actually consumed
                    lock (syncLock)
                    {
                        int originalLimit = getCurrentLimit();
                        int newLimit;

                        if (consumed == pendingConsume)
                        {
                            // Successfully consumed all intended permits
                            newLimit = targetLimit;
                        }
                        else
                        {
                            // We consumed fewer than requested; lower the limit by the number we consumed (but not below 0)
                            newLimit = Math.Max(0, originalLimit - consumed);
                            // Ensure we don't accidentally increase above originalLimit
                            newLimit = Math.Min(originalLimit, newLimit);
                        }

                        setCurrentLimit(newLimit);
                    }
                }
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, $"HLTB: AdjustSemaphoreLimit error ({context})"); } catch { }
            }
        }


        /// <summary>
        /// Tool for managing cookies for HowLongToBeat sessions.
        /// </summary>
        protected CookiesTools CookiesTools { get; }
        /// <summary>
        /// List of domains for which cookies are managed.
        /// </summary>
        protected List<string> CookiesDomains { get; }
        /// <summary>
        /// Path to the file where cookies are stored.
        /// </summary>
        internal string FileCookies { get; }

        private readonly Type HapDocType;
        private readonly bool HapAvailable;

        private static string SearchUrl { get; set; } = null;
        private static readonly object SearchUrlLock = new object();
        private static readonly SemaphoreSlim SearchUrlDiscoverySync = new SemaphoreSlim(1, 1);
        private const int ScriptDownloadTimeoutMs = 5000;

        private const int MaxParallelGameDataDownloads = 8;
        private const int GameDataDownloadTimeoutMs = 15000;

        private const int MaxParallelSearches = 24;

        // Replace unbounded dictionaries with bounded LRU caches to avoid unbounded memory growth
        private readonly LruCache<string, string> GamePageCache;
        private readonly LruCache<string, SearchResult> SearchCache;
        private SemaphoreSlim SearchSemaphore;
        private AdaptiveConcurrencyController SearchConcurrencyController;
        private readonly object SearchConcurrencySync = new object();
        private int CurrentSearchLimit;
        private int PersistentCacheHits = 0;
        private int InMemoryCacheHits = 0;
        private int PageFetches = 0;
        private PageCache PageCache;
        private AdaptiveConcurrencyController ConcurrencyController;
        private SemaphoreSlim DynamicSemaphore;
        private readonly object ConcurrencySync = new object();
        private int CurrentSemaphoreLimit;
        private const int SemaphoreUpperBound = 128;

        private readonly HttpClient httpClient;
        private readonly AsyncTokenBucketRateLimiter httpRateLimiter;
        private Task PageCacheInitTask;
        // Thread-local Random to provide jitter without creating many Sequential Random instances
        private static readonly ThreadLocal<Random> _rnd = new ThreadLocal<Random>(() => new Random(Guid.NewGuid().GetHashCode()));

        private readonly ConcurrentQueue<long> RecentSearchSamples = new ConcurrentQueue<long>();
        private const int RecentSamplesWindow = 200;

        private readonly ConcurrentQueue<int> RecentSearchStatusCodes = new ConcurrentQueue<int>();
        /// <summary>
        /// Timeout in milliseconds used by synchronous wrappers for operations that may fall back to WebView.
        /// </summary>
        public const int SyncRequestTimeoutMs = 60000;

        /// <summary>
        /// Timeout in milliseconds for the initial HTTP POST of the user games list before falling back to WebView.
        /// </summary>
        private const int UserGamesListHttpTimeoutMs = 15000;

        private const int RecentStatusWindow = 200;

        /// <summary>
        /// Outcome of a search API request against HowLongToBeat.
        /// </summary>
        internal enum ApiSearchOutcomeStatus
        {
            /// <summary>Search succeeded with one or more matching items.</summary>
            Success,
            /// <summary>Search succeeded (HTTP 2xx) with no matching items.</summary>
            Empty,
            /// <summary>Search failed due to HTTP 429 rate limiting after bounded retries.</summary>
            RateLimited,
            /// <summary>Search was blocked by a Client Challenge page.</summary>
            ClientChallenge,
            /// <summary>Search failed due to a network error or non-2xx HTTP status.</summary>
            Error,
            /// <summary>Search was canceled by the caller.</summary>
            Canceled
        }

        /// <summary>
        /// Detailed result returned by internal search helpers so callers can react to HTTP 429 or challenges without shared mutable state.
        /// </summary>
        internal sealed class ApiSearchOutcome
        {
            /// <summary>Parsed search result when available, otherwise null.</summary>
            public SearchResult Result { get; set; }

            /// <summary>Outcome classification.</summary>
            public ApiSearchOutcomeStatus Status { get; set; }

            /// <summary>HTTP status code received, or 0 when unavailable.</summary>
            public int HttpStatusCode { get; set; }
        }

        /// <summary>
        /// Result wrapper returned by <see cref="SearchTwoMethodWithStatusAsync"/>.
        /// </summary>
        internal sealed class HltbSearchBatchResult
        {
            /// <summary>Merged search candidates.</summary>
            public List<HltbSearch> Results { get; set; } = new List<HltbSearch>();

            /// <summary>True when at least one search call ended in unresolved HTTP 429 rate limiting.</summary>
            public bool RateLimited { get; set; }

            /// <summary>True when at least one search call was blocked by a Client Challenge.</summary>
            public bool ClientChallenge { get; set; }

            /// <summary>True when the search was canceled before completion.</summary>
            public bool Canceled { get; set; }
        }

        private DateTime SearchBackoffUntil = DateTime.MinValue;
        private int SearchBackoffLimit = 0;
        private int _consecutiveSearch429Count = 0;
        private readonly object BackoffSync = new object();
        private volatile bool _searchWebViewFallbackSeen;

        private const int DefaultSearchBackoffSeconds = 30;
        private const int MaxSearchBackoffSeconds = 120;
        private const int MaxSearch429Retries = 2;
        internal const int MaxSearch429WaitBudgetMs = ((MaxSearch429Retries + 1) * 45000) + (MaxSearch429Retries * MaxSearchBackoffSeconds * 1000);

        private string CachedAuthToken = null;
        private Dictionary<string, string> CachedAuthHeaderParts = null;
        private string CachedAuthEndpoint = null;
        private DateTime CachedAuthTokenExpiry = DateTime.MinValue;
        private readonly object AuthTokenSync = new object();
        private readonly object _clientChallengeNotifySync = new object();
        private DateTime _lastClientChallengeNotifyUtc = DateTime.MinValue;
        private static readonly TimeSpan ClientChallengeNotifyCooldown = TimeSpan.FromMinutes(5);

        private CancellationTokenSource monitorCts;
        private Task monitorTask;
        private readonly object monitorSync = new object();
        private bool _disposed = false;
        private const double DefaultHttpRateTokensPerSecond = 2d;
        private const int DefaultHttpRateBurstCapacity = 3;


        #region Urls

        private static string UrlBase => "https://howlongtobeat.com";

        private static string UrlLogin => UrlBase + "/login";
        private static string UrlLogOut => UrlBase + "/login?t=out";
        private static string UrlSearchWeb => UrlBase + "/?q={0}";

        private static string UrlUser => UrlBase + "/api/user";
        private static string UrlUserStats => UrlUser + "?n={0}&s=stats";
        private static string UrlUserStatsMore => UrlBase + "/user_stats_more";
        private static string UrlUserStatsGamesList => UrlUser + "/{0}/stats";
        private static string UrlUserGamesList => UrlUser + "/{0}/games/list";
        private static string UrlUserStatsGameDetails => UrlBase + "/user_games_detail";

        private static string UrlPostData => UrlBase + "/api/submit";
        private static string UrlPostDataEdit => UrlBase + "/submit/edit/{0}";

        private static string DefaultSearchApiEndpoint => "/api/search/site";

        /// <summary>
        /// Persisted or default HLTB search API path used when script discovery fails.
        /// </summary>
        private static string SearchEndPoint => GetPersistedSearchEndpoint();

        private static string UrlSearch => UrlBase + SearchEndPoint;

        private static string UrlGameImg => UrlBase + "/games/{0}";

        private static string UrlGame => UrlBase + "/game?id={0}";

        private static string UrlExportAll => UrlBase + "/user_export?all=1";

        #endregion


        private bool? _isConnected = null;
        /// <summary>
        /// Indicates if the user is currently connected (logged in).
        /// </summary>
        public bool? IsConnected { get => _isConnected; set => SetValue(ref _isConnected, value); }

        /// <summary>
        /// Raised when the login WebView dialog closes (success or cancel).
        /// </summary>
        public event EventHandler LoginCompleted;

        /// <summary>
        /// The username of the currently logged-in user.
        /// </summary>
        public string UserLogin { get; set; } = string.Empty;
        /// <summary>
        /// The user ID of the currently logged-in user.
        /// </summary>
        public int UserId { get; set; } = 0;


        /// <summary>
        /// Initializes a new instance of the <see cref="HowLongToBeatApi"/> class.
        /// </summary>
        public HowLongToBeatApi()
        {
            try
            {
                var handler = new HttpClientHandler();
                var prop = handler.GetType().GetProperty("MaxConnectionsPerServer");
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(handler, Math.Max(4, MaxParallelGameDataDownloads));
                }
                else
                {
                    Logger.Warn("HLTB: MaxConnectionsPerServer not available; using default connection limits");
                }

                httpClient = new HttpClient(handler)
                {
                    Timeout = System.Threading.Timeout.InfiniteTimeSpan
                };
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Web.UserAgent);
                try { httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", UrlBase); } catch { }
                try { httpClient.DefaultRequestHeaders.Add("accept", "application/json, text/javascript, */*; q=0.01"); } catch { }
                httpRateLimiter = new AsyncTokenBucketRateLimiter(DefaultHttpRateTokensPerSecond, DefaultHttpRateBurstCapacity);
                try
                {
                    Logger.Info($"HLTB rate limiter initialized: {DefaultHttpRateTokensPerSecond:0.##} req/s, burst={DefaultHttpRateBurstCapacity}");
                    Common.LogDebug($"HLTB RateLimiter init tokensPerSecond={DefaultHttpRateTokensPerSecond:0.##} burst={DefaultHttpRateBurstCapacity}");
                    Logger.Info($"HLTB concurrency defaults: search={MaxParallelSearches}, gameData={MaxParallelGameDataDownloads}");
                    Common.LogDebug($"HLTB Concurrency init search={MaxParallelSearches} gameData={MaxParallelGameDataDownloads}");
                }
                catch { }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "HLTB: HttpClient init failed");
                throw;
            }

            // Create default alias file if missing (non-fatal)
            try
            {
                GameNameAliases.EnsureAliasFileExists(PluginDatabase?.Plugin?.GetPluginUserDataPath());
            }
            catch { }

            // Cache HtmlAgilityPack availability once to avoid reflection on every request.
            Type hapType = null;
            try
            {
                hapType = Type.GetType("HtmlAgilityPack.HtmlDocument, HtmlAgilityPack");
            }
            catch { }
            HapDocType = hapType;
            HapAvailable = HapDocType != null;

            UserLogin = PluginDatabase.PluginSettings.UserLogin;
            HydrateSearchUrlFromSettings();

            CookiesDomains = new List<string>
            {
                ".howlongtobeat.com",
                "howlongtobeat.com",
                "www.howlongtobeat.com",
                ".www.howlongtobeat.com"
            };
            string pathData = PluginDatabase.Paths.PluginUserDataPath;
            FileCookies = Path.Combine(pathData, CommonPlayniteShared.Common.Paths.GetSafePathName($"HowLongToBeat.dat"));
            CookiesTools = new CookiesTools(
                PluginDatabase.PluginName,
                "HowLongToBeat",
                FileCookies,
                CookiesDomains
            );

            try
            {
                var exists = File.Exists(FileCookies);
                long size = 0;
                if (exists)
                {
                    try { size = new FileInfo(FileCookies).Length; } catch { }
                }

                Logger.Info($"HLTB Auth: cookie file='{FileCookies}' exists={exists} size={size}");
                if (exists)
                {
                    LogCookieSummary("startup stored", CookiesTools.GetStoredCookies());
                }
            }
            catch { }

            try
            {
                PageCacheInitTask = Task.Run(() =>
                {
                    PageCache localPc = null;
                    try
                    {
                        localPc = new PageCache(PluginDatabase.Plugin.GetPluginUserDataPath());
                        if (!_disposed)
                        {
                            PageCache = localPc;
                            localPc = null;
                        }
                        else
                        {
                            try { (localPc as IDisposable)?.Dispose(); } catch { }
                            localPc = null;
                        }
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false);
                        try { Logger.Warn("HLTB: PageCache init failed; proceeding without persistent cache"); } catch { }
                        if (localPc != null)
                        {
                            try { (localPc as IDisposable)?.Dispose(); } catch { }
                            localPc = null;
                        }
                    }
                });

                // Observe any exceptions from the init task so they don't go unobserved
                PageCacheInitTask.ContinueWith(t =>
                {
                    try
                    {
                        if (t.IsFaulted && t.Exception != null)
                        {
                            Common.LogError(t.Exception, false);
                        }
                    }
                    catch { }
                }, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false);
            }

            // Configure bounded in-memory caches to avoid unbounded growth during large imports
            // Sizes are conservative defaults; can be tuned via settings later.
            GamePageCache = new LruCache<string, string>(capacity: 2000, ttl: TimeSpan.FromHours(6));
            SearchCache = new LruCache<string, SearchResult>(capacity: 2000, ttl: TimeSpan.FromHours(6));

            try
            {
                ConcurrencyController = new AdaptiveConcurrencyController(MaxParallelGameDataDownloads, 4, SemaphoreUpperBound, TimeSpan.FromSeconds(2));
                DynamicSemaphore = new SemaphoreSlim(MaxParallelGameDataDownloads, SemaphoreUpperBound);
                CurrentSemaphoreLimit = MaxParallelGameDataDownloads;
                try
                {
                    SearchConcurrencyController = new AdaptiveConcurrencyController(MaxParallelSearches, 2, SemaphoreUpperBound, TimeSpan.FromSeconds(2));
                    CurrentSearchLimit = MaxParallelSearches;
                    SearchSemaphore = new SemaphoreSlim(MaxParallelSearches, SemaphoreUpperBound);
                }
                catch (Exception ex)
                {
                    try { Logger.Warn(ex, "HLTB: Search concurrency controller init failed; using basic semaphore"); } catch { }
                    SearchSemaphore = new SemaphoreSlim(MaxParallelSearches);
                    CurrentSearchLimit = MaxParallelSearches;
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false);
                try { Logger.Warn("HLTB: Adaptive concurrency init failed; using basic semaphore defaults"); } catch { }
                DynamicSemaphore = new SemaphoreSlim(MaxParallelGameDataDownloads);
                CurrentSemaphoreLimit = MaxParallelGameDataDownloads;
            }

        }

        public void StopMonitoring()
        {
            try
            {
                var task = monitorTask;
                var cts = monitorCts;

                try { cts?.Cancel(); } catch { }

                if (task != null)
                {
                    try { task.Wait(5000); } catch { }
                }

                try { cts?.Dispose(); } catch { }
                monitorCts = null;
                monitorTask = null;
            }
            catch { }
        }

        private async Task WaitForHttpRateLimitAsync(string operation, string url, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (httpRateLimiter == null)
            {
                return;
            }

            try
            {
                int waitedMs = await httpRateLimiter.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (waitedMs > 0)
                {
                    try { Logger.Info($"HLTB rate limiter: waited {waitedMs}ms before {operation} '{url}'"); } catch { }
                    try { Common.LogDebug($"HLTB RateLimiter wait operation={operation} waitedMs={waitedMs} url='{url}'"); } catch { }
                }
                else
                {
                    try { Common.LogDebug($"HLTB RateLimiter pass operation={operation} waitedMs=0 url='{url}'"); } catch { }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, $"HLTB rate limiter check failed for {operation} '{url}'"); } catch { }
            }
        }

        private void EnsureMonitoringStarted()
        {
            if (_disposed) return;
            lock (monitorSync)
            {
                if (monitorTask != null && !monitorTask.IsCompleted && monitorCts != null && !monitorCts.IsCancellationRequested)
                {
                    return;
                }

                try { monitorCts?.Dispose(); } catch { }
                monitorCts = new CancellationTokenSource();
                try
                {
                    monitorTask = Task.Run(async () =>
                    {
                        var token = monitorCts.Token;
                        try
                        {
                            while (!token.IsCancellationRequested)
                            {
                                try
                                {
                                    if (token.IsCancellationRequested) break;
                                    await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException)
                                {
                                    break;
                                }
                                catch (Exception) { }
                                try
                                {
                                    int searchTarget;
                                    bool searchForced = false;
                                    try
                                    {
                                        int fixedTarget = MaxParallelSearches;
                                        lock (BackoffSync)
                                        {
                                            if (SearchBackoffLimit > 0 && DateTime.UtcNow < SearchBackoffUntil)
                                            {
                                                searchTarget = Math.Min(fixedTarget, SearchBackoffLimit);
                                            }
                                            else
                                            {
                                                searchTarget = fixedTarget;
                                            }
                                        }
                                        searchForced = true;
                                    }
                                    catch
                                    {
                                        searchTarget = SearchConcurrencyController?.TargetConcurrency ?? MaxParallelSearches;
                                    }

                                    int searchAvailable = 0;
                                    int searchInFlight = 0;
                                    int gameTarget = 0;
                                    int gameAvailable = 0;
                                    int gameInFlight = 0;
                                    try
                                    {
                                        searchAvailable = SearchSemaphore?.CurrentCount ?? 0;
                                        searchInFlight = Math.Max(0, searchTarget - searchAvailable);

                                        gameTarget = ConcurrencyController?.TargetConcurrency ?? MaxParallelGameDataDownloads;
                                        gameAvailable = DynamicSemaphore?.CurrentCount ?? 0;
                                        gameInFlight = Math.Max(0, gameTarget - gameAvailable);
                                    }
                                    catch (ObjectDisposedException) { break; }
                                    catch (InvalidOperationException) { break; }

                                    var samples = RecentSearchSamples.ToArray();
                                    double avg = samples.Length > 0 ? samples.Average() : 0;
                                    double median = 0;
                                    double p90 = 0;
                                    if (samples.Length > 0)
                                    {
                                        var ordered = samples.OrderBy(x => x).ToArray();
                                        median = ordered[ordered.Length / 2];
                                        p90 = ordered[Math.Max(0, (int)Math.Floor(ordered.Length * 0.9) - 1)];
                                    }

                                    Common.LogDebug($"HLTB Summary: searchTarget={searchTarget} searchInFlight={searchInFlight} gameTarget={gameTarget} gameInFlight={gameInFlight} avgSearchMs={Math.Round(avg, 1)} medianSearchMs={Math.Round(median, 1)} p90SearchMs={Math.Round(p90, 1)} persistentCacheHits={PersistentCacheHits} inMemoryCacheHits={InMemoryCacheHits} pageFetches={PageFetches} forced={searchForced}");
                                }
                                catch (Exception ex)
                                {
                                    try { Logger.Error(ex, "HLTB monitor loop error"); } catch { }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            try { Logger.Error(ex, "HLTB monitor task terminated unexpectedly"); } catch { }
                        }
                    });
                }
                catch (Exception ex)
                {
                    try { Logger.Error(ex, "Failed to start HLTB monitor task"); } catch { }
                }
            }
        }

        ~HowLongToBeatApi()
        {
            try { Dispose(false); } catch { }
        }

        public void Dispose()
        {
            Dispose(true);
            try { GC.SuppressFinalize(this); } catch { }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            _disposed = true;

            if (disposing)
            {
                try
                {
                    // Use StopMonitoring as single shutdown path; it will cancel and cleanup without blocking.
                    try { StopMonitoring(); } catch { }
                }
                catch { }
                finally
                {
                    monitorTask = null;
                    monitorCts = null;
                }

                try { ConcurrencyController?.Dispose(); } catch { }
                ConcurrencyController = null;
                try { SearchConcurrencyController?.Dispose(); } catch { }
                SearchConcurrencyController = null;

                try { DynamicSemaphore?.Dispose(); } catch { }
                DynamicSemaphore = null;
                try { SearchSemaphore?.Dispose(); } catch { }
                SearchSemaphore = null;

                try { httpClient?.Dispose(); } catch { }

                // Dispose page cache if it implements IDisposable
                try
                {
                    if (PageCache is IDisposable disposableCache)
                    {
                        try { disposableCache.Dispose(); } catch { }
                    }
                }
                catch { }
                PageCache = null;
            }
        }


        private static HltbData MapGameDataToHltbData(GameData gameData)
        {
            if (gameData == null)
            {
                return null;
            }

            return new HltbData
            {
                MainStoryClassic = gameData.CompMain,
                MainExtraClassic = gameData.CompPlus,
                CompletionistClassic = gameData.Comp100,
                SoloClassic = gameData.CompAll,
                CoOpClassic = gameData.InvestedCo,
                VsClassic = gameData.InvestedMp,

                MainStoryMedian = gameData.CompMainMed,
                MainExtraMedian = gameData.CompPlusMed,
                CompletionistMedian = gameData.Comp100Med,
                SoloMedian = gameData.CompAllMed,
                CoOpMedian = gameData.InvestedCoMed,
                VsMedian = gameData.InvestedMpMed,

                MainStoryAverage = gameData.CompMainAvg,
                MainExtraAverage = gameData.CompPlusAvg,
                CompletionistAverage = gameData.Comp100Avg,
                SoloAverage = gameData.CompAllAvg,
                CoOpAverage = gameData.InvestedCoAvg,
                VsAverage = gameData.InvestedMpAvg,

                MainStoryRushed = gameData.CompMainL,
                MainExtraRushed = gameData.CompPlusL,
                CompletionistRushed = gameData.Comp100L,
                SoloRushed = gameData.CompAllL,
                CoOpRushed = gameData.InvestedCoL,
                VsRushed = gameData.InvestedMpL,

                MainStoryLeisure = gameData.CompMainH,
                MainExtraLeisure = gameData.CompPlusH,
                CompletionistLeisure = gameData.Comp100H,
                SoloLeisure = gameData.CompAllH,
                CoOpLeisure = gameData.InvestedCoH,
                VsLeisure = gameData.InvestedMpH
            };
        }

        /// <summary>
        /// Fills source URL and cover image URL on <paramref name="entry"/> when they are still empty.
        /// </summary>
        private void ApplyPageMetadataIfMissing(HltbDataUser entry, GameData gameData)
        {
            if (entry == null || gameData == null)
            {
                return;
            }

            bool setUrl = false;
            bool setUrlImg = false;
            bool setName = false;
            bool setPlatform = false;

            string id = entry.Id?.Trim();
            if (!id.IsNullOrEmpty() && entry.Url.IsNullOrEmpty())
            {
                entry.Url = string.Format(UrlGame, id);
                setUrl = true;
            }

            if (entry.UrlImg.IsNullOrEmpty() && !gameData.GameImage.IsNullOrEmpty())
            {
                entry.UrlImg = string.Format(UrlGameImg, gameData.GameImage);
                setUrlImg = true;
            }

            if (entry.Name.IsNullOrEmpty() && !gameData.GameName.IsNullOrEmpty())
            {
                entry.Name = gameData.GameName;
                setName = true;
            }

            if (entry.Platform.IsNullOrEmpty() && !gameData.ProfilePlatform.IsNullOrEmpty())
            {
                entry.Platform = gameData.ProfilePlatform;
                setPlatform = true;
            }

            if (setUrl || setUrlImg || setName || setPlatform)
            {
                Logger.Info(string.Format(
                    "HLTB ApplyPageMetadataIfMissing id={0}: setUrl={1} setUrlImg={2} setName={3} setPlatform={4} url='{5}' urlImg='{6}'",
                    id ?? string.Empty,
                    setUrl,
                    setUrlImg,
                    setName,
                    setPlatform,
                    entry.Url ?? string.Empty,
                    entry.UrlImg ?? string.Empty));
            }
            else
            {
                Common.LogDebug(string.Format(
                    "HLTB ApplyPageMetadataIfMissing id={0}: nothing to fill (already present)",
                    id ?? string.Empty));
            }
        }

        /// <summary>
        /// Retrieves game data from HowLongToBeat by game ID.
        /// </summary>
        /// <param name="id">The game ID.</param>
        /// <returns>Returns <see cref="HltbData"/> with game times, or null if not found.</returns>
        private async Task<HltbData> GetGameData(string id, CancellationToken cancellationToken = default)
        {
            Common.LogDebug(string.Format("HLTB GetGameData: mapping page data to HltbData for id={0}", id));
            GameData gameData = await GetGamePageDataAsync(id, cancellationToken).ConfigureAwait(false);
            return gameData == null ? null : MapGameDataToHltbData(gameData);
        }

        /// <summary>
        /// Fetches and parses the HLTB game page for a game ID.
        /// </summary>
        /// <param name="id">The HLTB game ID.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>Parsed page <see cref="GameData"/>, or null when not found.</returns>
        private async Task<GameData> GetGamePageDataAsync(string id, CancellationToken cancellationToken = default)
        {
            try { EnsureMonitoringStarted(); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var init = PageCacheInitTask;
                if (init != null && PageCache == null)
                {
                    await Task.WhenAny(init, Task.Delay(500)).ConfigureAwait(false);
                }
            }
            catch { }
            DateTime startTime = DateTime.UtcNow;
            Logger.Info(string.Format("HLTB GetGamePageData START id={0}", id));
            Common.LogDebug(string.Format(
                "HLTB GetGamePageData START id={0} task={1} thread={2}",
                id,
                Task.CurrentId,
                Thread.CurrentThread.ManagedThreadId));

            try
            {
                string jsonData = null;
                try
                {
                    if (PageCache != null && PageCache.TryGetJson(id, out string cachedJson))
                    {
                        jsonData = cachedJson;
                        try { System.Threading.Interlocked.Increment(ref PersistentCacheHits); } catch { }
                        Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - persistent cache hit (jsonLength={1})", id, cachedJson?.Length ?? 0));
                    }
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                }

                int attempts = 0;
                if (string.IsNullOrEmpty(jsonData))
                {
                    string response = string.Empty;
                    int maxAttempts = 3;
                    int baseDelayMs = 300;
                    var rnd = _rnd.Value;
                    while (attempts < maxAttempts)
                    {
                        attempts++;
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (GamePageCache.TryGetValue(id, out string cached))
                            {
                                response = cached;
                                try { System.Threading.Interlocked.Increment(ref InMemoryCacheHits); } catch { }
                                Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - in-memory HTML cache hit (htmlLength={1})", id, cached?.Length ?? 0));
                            }
                            else
                            {
                                try
                                {
                                    string gameUrl = string.Format(UrlGame, id);
                                    await WaitForHttpRateLimitAsync("GET game page", gameUrl, cancellationToken).ConfigureAwait(false);
                                    using (var httpResp = await httpClient.GetAsync(gameUrl, cancellationToken).ConfigureAwait(false))
                                    {
                                        if (!httpResp.IsSuccessStatusCode)
                                        {
                                            var code = (int)httpResp.StatusCode;
                                            Logger.Warn(string.Format("HLTB GetGamePageData id={0} - HTTP {1}", id, code));
                                            Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - HTTP {1} fetching page", id, code));
                                            response = string.Empty;
                                        }
                                        else
                                        {
                                            response = await httpResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                        }
                                    }
                                }
                                catch (HttpRequestException hre)
                                {
                                    Common.LogError(hre, false, false, PluginDatabase.PluginName);
                                    response = string.Empty;
                                }
                            }

                            if (!response.IsNullOrEmpty() && LooksLikeClientChallenge(response))
                            {
                                try { Logger.Warn(string.Format("HLTB GetGamePageData id={0} - Client Challenge HTML (attempt={1}); trying WebView fallback", id, attempts)); } catch { }
                                try
                                {
                                    string gameUrl = string.Format(UrlGame, id);
                                    List<HttpCookie> cookies = CookiesTools.GetStoredCookies();
                                    using (CancellationTokenSource wvCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                                    {
                                        wvCts.CancelAfter(TimeSpan.FromSeconds(60));
                                        Tuple<string, List<HttpCookie>> wv = await Web.DownloadSourceDataWebView(
                                            gameUrl,
                                            cookies,
                                            true,
                                            CookiesDomains,
                                            false,
                                            true,
                                            null,
                                            wvCts.Token).ConfigureAwait(false);
                                        if (wv?.Item2 != null && wv.Item2.Count > 0)
                                        {
                                            CookiesTools.SetStoredCookies(wv.Item2);
                                        }

                                        response = wv?.Item1 ?? string.Empty;
                                        Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - WebView responseLen={1}", id, response.Length));
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception wvEx)
                                {
                                    Common.LogError(wvEx, false, false, PluginDatabase.PluginName);
                                    response = string.Empty;
                                }
                            }

                            if (!response.IsNullOrEmpty())
                            {
                                string maybeJson = UtilityTools.GetJsonInString(response, @"<script[ ]?id=""__NEXT_DATA__""[ ]?type=""application/json"">");
                                if (!maybeJson.IsNullOrEmpty())
                                {
                                    GamePageCache.TryAdd(id, response);
                                    try
                                    {
                                        PageCache?.Set(id, maybeJson);
                                    }
                                    catch (Exception ex)
                                    {
                                        Common.LogError(ex, false, false, PluginDatabase.PluginName);
                                    }
                                    try { System.Threading.Interlocked.Increment(ref PageFetches); } catch { }
                                    jsonData = maybeJson;
                                    break;
                                }
                                else
                                {
                                    if (LooksLikeClientChallenge(response))
                                    {
                                        try { Logger.Warn(string.Format("HLTB GetGamePageData id={0} - still Client Challenge after WebView (attempt={1})", id, attempts)); } catch { }
                                        NotifyClientChallengeOnce();
                                    }
                                    else
                                    {
                                        Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - extracted JSON empty or incomplete (attempt={1})", id, attempts));
                                    }

                                    response = string.Empty;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, false, PluginDatabase.PluginName);
                        }

                        if (attempts < maxAttempts)
                        {
                            var jitter = rnd.Next(0, 200);
                            var delay = baseDelayMs * attempts + jitter;
                            Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - retry {1} after {2}ms", id, attempts, delay));
                            try { await Task.Delay(delay, cancellationToken); } catch (OperationCanceledException) { throw; }
                        }
                    }
                }
                if (string.IsNullOrEmpty(jsonData))
                {
                    Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - no __NEXT_DATA__ JSON after {1} attempt(s)", id, attempts));
                    Logger.Warn(string.Format("HLTB GetGamePageData: no JSON for id={0}", id));
                    double elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                    try { ConcurrencyController?.ReportSample(elapsed, false); } catch { }
                    Logger.Info(string.Format("HLTB GetGamePageData DONE id={0} ok=false elapsed={1:F0}ms", id, elapsed));
                    return null;
                }

                _ = Serialization.TryFromJson(jsonData, out NEXT_DATA next_data, out Exception parseEx);
                if (parseEx != null)
                {
                    Common.LogError(parseEx, false, false, PluginDatabase.PluginName);
                }

                GameData gameData = next_data?.Props?.PageProps?.Game?.Data?.Game != null
                    ? next_data.Props.PageProps.Game.Data.Game.FirstOrDefault()
                    : null;

                if (gameData != null)
                {
                    double elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                    try { ConcurrencyController?.ReportSample(elapsed, true); } catch { }
                    Logger.Info(string.Format(
                        "HLTB GetGamePageData DONE id={0} ok=true elapsed={1:F0}ms name='{2}' compMain={3}s",
                        id,
                        elapsed,
                        gameData.GameName ?? string.Empty,
                        gameData.CompMain));
                    Common.LogDebug(string.Format("HLTB GetGamePageData id={0} - parsed gameImage='{1}'", id, gameData.GameImage ?? string.Empty));
                    return gameData;
                }
                else
                {
                    Logger.Warn(string.Format("HLTB GetGamePageData: __NEXT_DATA__ parsed but no game entry for id={0}", id));
                    double elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;
                    try { ConcurrencyController?.ReportSample(elapsed, false); } catch { }
                    Logger.Info(string.Format("HLTB GetGamePageData DONE id={0} ok=false elapsed={1:F0}ms", id, elapsed));
                    return null;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                Logger.Info(string.Format("HLTB GetGamePageData ERROR id={0} elapsed={1:F0}ms", id, (DateTime.UtcNow - startTime).TotalMilliseconds));
            }

            return null;
        }

        /// <summary>
        /// Updates the HLTB data for a user game entry.
        /// </summary>
        /// <param name="hltbDataUser">The user game data to update.</param>
        /// <returns>Returns the updated <see cref="HltbDataUser"/>.</returns>
        public async Task<HltbDataUser> UpdateGameData(HltbDataUser hltbDataUser)
        {
            if (hltbDataUser == null || hltbDataUser.Id.IsNullOrEmpty())
            {
                return hltbDataUser;
            }

            Logger.Info(string.Format(
                "HLTB UpdateGameData START: hltbId='{0}' name='{1}' urlBefore='{2}' urlImgBefore='{3}'",
                hltbDataUser.Id,
                hltbDataUser.Name ?? string.Empty,
                hltbDataUser.Url ?? string.Empty,
                hltbDataUser.UrlImg ?? string.Empty));

            try
            {
                GameData gameData = await GetGamePageDataAsync(hltbDataUser.Id).ConfigureAwait(false);
                if (gameData == null)
                {
                    Logger.Warn(string.Format("HLTB UpdateGameData: no page data for hltbId='{0}'", hltbDataUser.Id));
                    return hltbDataUser;
                }

                HltbData hltbData = MapGameDataToHltbData(gameData);
                hltbDataUser.GameHltbData = hltbData ?? hltbDataUser.GameHltbData;
                ApplyPageMetadataIfMissing(hltbDataUser, gameData);

                Logger.Info(string.Format(
                    "HLTB UpdateGameData DONE: hltbId='{0}' main={1}s timeToBeat={2}s url='{3}' urlImg='{4}'",
                    hltbDataUser.Id,
                    hltbDataUser.GameHltbData?.MainStoryClassic ?? 0,
                    hltbDataUser.GameHltbData?.TimeToBeat ?? 0,
                    hltbDataUser.Url ?? string.Empty,
                    hltbDataUser.UrlImg ?? string.Empty));

                return hltbDataUser;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                Logger.Warn(string.Format("HLTB UpdateGameData FAILED hltbId='{0}': {1}", hltbDataUser.Id, ex.Message));
                return null;
            }
        }


        #region Search

        /// <summary>
        /// Returns the search API path from plugin settings, or <see cref="DefaultSearchApiEndpoint"/>.
        /// </summary>
        private static string GetPersistedSearchEndpoint()
        {
            try
            {
                string fromSettings = PluginDatabase?.PluginSettings?.SearchApiEndpoint;
                if (!fromSettings.IsNullOrWhiteSpace())
                {
                    return NormalizeSearchApiEndpoint(fromSettings);
                }
            }
            catch { }

            return DefaultSearchApiEndpoint;
        }

        /// <summary>
        /// Normalizes a search API path to <c>/api/…</c> form.
        /// </summary>
        private static string NormalizeSearchApiEndpoint(string endpoint)
        {
            if (endpoint.IsNullOrWhiteSpace())
            {
                return DefaultSearchApiEndpoint;
            }

            endpoint = endpoint.Trim();
            if (!endpoint.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = "/api/" + endpoint.TrimStart('/');
            }

            return endpoint;
        }

        /// <summary>
        /// Returns true for obsolete HLTB search paths that must not be persisted.
        /// </summary>
        private static bool IsLegacySearchEndpoint(string endpoint)
        {
            if (endpoint.IsNullOrWhiteSpace())
            {
                return true;
            }

            if (string.Equals(endpoint, "/api/bleed", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(endpoint, "/api/find", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string trimmed = endpoint.Trim('/');
            if (trimmed.StartsWith("api/", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(4);
            }

            return string.Equals(trimmed, "find", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "bleed", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Loads the persisted search endpoint into the in-session <see cref="SearchUrl"/> cache.
        /// </summary>
        private static void HydrateSearchUrlFromSettings()
        {
            string persisted = GetPersistedSearchEndpoint();
            CacheSearchUrlInMemory(persisted);
            try { Common.LogDebug($"HLTB search: hydrated SearchUrl from settings endpoint='{persisted}'"); } catch { }
        }

        /// <summary>
        /// Updates the in-session search endpoint cache.
        /// </summary>
        private static void CacheSearchUrlInMemory(string endpoint)
        {
            if (endpoint.IsNullOrWhiteSpace())
            {
                return;
            }

            lock (SearchUrlLock)
            {
                SearchUrl = endpoint;
            }
        }

        /// <summary>
        /// Uses the persisted search endpoint as fallback and refreshes the in-session cache.
        /// </summary>
        private static string UsePersistedSearchEndpointFallback(string reason)
        {
            string endpoint = SearchEndPoint;
            CacheSearchUrlInMemory(endpoint);
            try { Logger.Warn($"HLTB search: {reason}; using persisted endpoint '{endpoint}'"); } catch { }
            return endpoint;
        }

        /// <summary>
        /// Saves a search endpoint to plugin settings after a successful auth init.
        /// </summary>
        private void PersistSearchApiEndpoint(string apiEndpoint)
        {
            try
            {
                if (apiEndpoint.IsNullOrWhiteSpace() || IsLegacySearchEndpoint(apiEndpoint))
                {
                    return;
                }

                string normalized = NormalizeSearchApiEndpoint(apiEndpoint);
                var settings = PluginDatabase?.PluginSettings;
                var plugin = PluginDatabase?.Plugin;
                if (settings == null || plugin == null)
                {
                    return;
                }

                if (string.Equals(settings.SearchApiEndpoint ?? string.Empty, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                settings.SearchApiEndpoint = normalized;
                plugin.SavePluginSettings(settings);
                CacheSearchUrlInMemory(normalized);
                try { Logger.Info($"HLTB search: persisted endpoint '{normalized}' to settings"); } catch { }
                Common.LogDebug($"HLTB search: persisted endpoint='{normalized}'");
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
        }

        /// <summary>
        /// Clears the in-session discovered search endpoint so the next lookup can re-scrape or use <see cref="SearchEndPoint"/>.
        /// </summary>
        /// <param name="reason">Short explanation for logs.</param>
        private void ClearDiscoveredSearchUrl(string reason)
        {
            lock (SearchUrlLock)
            {
                if (SearchUrl.IsNullOrEmpty())
                {
                    return;
                }

                try { Logger.Warn($"HLTB search: clearing discovered endpoint '{SearchUrl}' ({reason})"); } catch { }
                SearchUrl = null;
            }
        }

        /// <summary>
        /// Retrieves the search URL from the website scripts, or falls back to <see cref="SearchEndPoint"/>.
        /// Concurrent callers share a single in-flight discovery (single-flight).
        /// </summary>
        /// <param name="forceRediscover">When true, ignores the cached discovered endpoint and re-scrapes the site.</param>
        /// <returns>The search API path (for example <c>/api/search/site</c>).</returns>
        private async Task<string> GetSearchUrl(bool forceRediscover = false)
        {
            if (!forceRediscover && !SearchUrl.IsNullOrEmpty() && !SearchUrl.Contains("error"))
            {
                try { Logger.Info($"HLTB search: using cached discovered endpoint '{SearchUrl}'"); } catch { }
                Common.LogDebug($"GetSearchUrl: cache hit endpoint='{SearchUrl}'");
                return SearchUrl;
            }

            await SearchUrlDiscoverySync.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!forceRediscover && !SearchUrl.IsNullOrEmpty() && !SearchUrl.Contains("error"))
                {
                    Common.LogDebug($"GetSearchUrl: cache hit after discovery wait endpoint='{SearchUrl}'");
                    return SearchUrl;
                }

                if (forceRediscover)
                {
                    SearchUrl = null;
                    try { Logger.Info("HLTB search: re-discovering search endpoint (forced)"); } catch { }
                }

                return await DiscoverSearchUrlAsync().ConfigureAwait(false);
            }
            finally
            {
                try { SearchUrlDiscoverySync.Release(); } catch { }
            }
        }

        /// <summary>
        /// Scrapes HLTB scripts for the search API path. Must run under <see cref="SearchUrlDiscoverySync"/>.
        /// </summary>
        private async Task<string> DiscoverSearchUrlAsync()
        {
            try
            {
                string url = UrlBase;

                string response = null;
                using (var cts = new CancellationTokenSource(ScriptDownloadTimeoutMs))
                {
                    try
                    {
                        await WaitForHttpRateLimitAsync("GET homepage", url, cts.Token).ConfigureAwait(false);
                        using (var httpResp = await httpClient.GetAsync(url, cts.Token).ConfigureAwait(false))
                        {
                            if (!httpResp.IsSuccessStatusCode)
                            {
                                return UsePersistedSearchEndpointFallback($"homepage HTTP {(int)httpResp.StatusCode}");
                            }

                            response = await httpResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        }
                    }
                    catch (TaskCanceledException)
                    {
                        return UsePersistedSearchEndpointFallback($"homepage timeout ({ScriptDownloadTimeoutMs}ms)");
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                        return UsePersistedSearchEndpointFallback("homepage download error");
                    }
                }

                List<string> scriptUrls = ExtractScriptUrlsWithHap(response) ?? new List<string>();
                if (scriptUrls.Count == 0)
                {
                    var matches = MyRegex().Matches(response);
                    foreach (Match match in matches)
                    {
                        scriptUrls.Add(match.Groups[1].Value);
                    }
                }

                var ordered = scriptUrls.Where(s => s.Contains("_app-")).Concat(scriptUrls).Where(s => !string.IsNullOrEmpty(s)).Distinct();
                foreach (string sUrl in ordered)
                {
                    string scriptUrl = sUrl;
                    if (!scriptUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        scriptUrl = UrlBase + scriptUrl;
                    }

                    string scriptContent = null;
                    using (var ctsScript = new CancellationTokenSource(ScriptDownloadTimeoutMs))
                    {
                        try
                        {
                            await WaitForHttpRateLimitAsync("GET script", scriptUrl, ctsScript.Token).ConfigureAwait(false);
                            using (var scriptResp = await httpClient.GetAsync(scriptUrl, ctsScript.Token).ConfigureAwait(false))
                            {
                                if (!scriptResp.IsSuccessStatusCode)
                                {
                                    try { Logger.Warn($"HTTP {(int)scriptResp.StatusCode} downloading {scriptUrl}"); } catch { }
                                    continue;
                                }

                                scriptContent = await scriptResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            }
                        }
                        catch (TaskCanceledException)
                        {
                            try { Logger.Warn($"Timeout {ScriptDownloadTimeoutMs}ms downloading {scriptUrl}"); } catch { }
                            continue;
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, true, PluginDatabase.PluginName);
                            continue;
                        }
                    }

                    string pattern = "fetch\\s*\\(\\s*[\"']\\/api\\/([a-zA-Z0-9_\\/]+)[^\"']*[\"']\\s*,\\s*\\{[^}]*method:\\s*[\"']POST[\"'][^}]*\\}";
                    var searchMatch = Regex.Match(scriptContent, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
                    if (searchMatch.Success)
                    {
                        // Keep the full path (e.g. "search/site"); truncating to the first segment
                        // produced a dead "/api/search" after HLTB moved the POST endpoint.
                        string suffix = searchMatch.Groups[1].Value?.Trim('/');
                        if (suffix.IsNullOrEmpty())
                        {
                            continue;
                        }

                        string firstSegment = suffix.Contains("/") ? suffix.Split('/')[0] : suffix;
                        if (!string.Equals(firstSegment, "find", StringComparison.OrdinalIgnoreCase))
                        {
                            string discovered = "/api/" + suffix;
                            bool newlyCached = false;
                            lock (SearchUrlLock)
                            {
                                if (SearchUrl.IsNullOrEmpty())
                                {
                                    SearchUrl = discovered;
                                    newlyCached = true;
                                }
                            }

                            if (newlyCached)
                            {
                                try { Logger.Info($"HLTB search: discovered endpoint '{SearchUrl}' from script '{scriptUrl}'"); } catch { }
                            }

                            Common.LogDebug($"GetSearchUrl: discovered suffix='{suffix}' endpoint='{SearchUrl}' newlyCached={newlyCached}");
                            return SearchUrl;
                        }

                        Common.LogDebug($"GetSearchUrl: ignoring legacy endpoint suffix 'find' in '{scriptUrl}'");
                    }
                }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }

            return UsePersistedSearchEndpointFallback("no endpoint discovered from scripts");
        }

        /// <summary>
        /// Resolves auth headers for an API search, with cache invalidation and <see cref="SearchEndPoint"/> fallback.
        /// </summary>
        /// <param name="gameName">Game name used for diagnostic logs.</param>
        /// <returns>
        /// Item1: header dictionary; Item2: API path used for the search POST.
        /// Returns null when auth cannot be obtained.
        /// </returns>
        private async Task<Tuple<Dictionary<string, string>, string>> ResolveSearchAuthHeadersAsync(string gameName)
        {
            string searchUrl = await GetSearchUrl().ConfigureAwait(false);
            Dictionary<string, string> headerParts = await GetAuthToken(searchUrl).ConfigureAwait(false);
            if (headerParts != null)
            {
                Common.LogDebug($"ResolveSearchAuthHeaders: auth ok endpoint='{searchUrl}' game='{gameName}'");
                return Tuple.Create(headerParts, searchUrl);
            }

            try { Logger.Warn($"HLTB search: auth init failed for endpoint='{searchUrl}' game='{gameName}'"); } catch { }

            if (string.Equals(searchUrl, SearchEndPoint, StringComparison.OrdinalIgnoreCase))
            {
                try { Logger.Warn($"HLTB search: auth unavailable on SearchEndPoint '{SearchEndPoint}'; search aborted for '{gameName}'"); } catch { }
                return null;
            }

            ClearDiscoveredSearchUrl("auth init failed for discovered endpoint");
            string rediscoveredUrl = await GetSearchUrl(forceRediscover: true).ConfigureAwait(false);
            if (!string.Equals(rediscoveredUrl, searchUrl, StringComparison.OrdinalIgnoreCase))
            {
                headerParts = await GetAuthToken(rediscoveredUrl).ConfigureAwait(false);
                if (headerParts != null)
                {
                    try { Logger.Info($"HLTB search: auth ok after re-discover endpoint='{rediscoveredUrl}' game='{gameName}'"); } catch { }
                    return Tuple.Create(headerParts, rediscoveredUrl);
                }

                try { Logger.Warn($"HLTB search: auth init failed after re-discover endpoint='{rediscoveredUrl}' game='{gameName}'"); } catch { }
            }

            if (!string.Equals(rediscoveredUrl, SearchEndPoint, StringComparison.OrdinalIgnoreCase))
            {
                try { Logger.Warn($"HLTB search: retrying auth with SearchEndPoint '{SearchEndPoint}' game='{gameName}'"); } catch { }
                headerParts = await GetAuthToken(SearchEndPoint).ConfigureAwait(false);
                if (headerParts != null)
                {
                    try { Logger.Info($"HLTB search: auth ok using SearchEndPoint '{SearchEndPoint}' game='{gameName}'"); } catch { }
                    return Tuple.Create(headerParts, SearchEndPoint);
                }

                try { Logger.Warn($"HLTB search: auth init failed on SearchEndPoint '{SearchEndPoint}' game='{gameName}'"); } catch { }
            }

            return null;
        }

        /// <summary>
        /// Retrieves the authentication token.
        /// </summary>
        /// <returns>The auth token.</returns>
        private async Task<Dictionary<string, string>> GetAuthToken(string apiEndpoint)
        {
            try
            {
                // Double-checked locking: quick snapshot first to avoid locking in common case
                var snapshotToken = CachedAuthToken;
                var snapshotExpiry = CachedAuthTokenExpiry;
                var snapshotHeaders = CachedAuthHeaderParts;
                var snapshotEndpoint = CachedAuthEndpoint;
                if (!string.IsNullOrEmpty(snapshotToken)
                    && DateTime.UtcNow < snapshotExpiry
                    && snapshotHeaders != null
                    && string.Equals(snapshotEndpoint ?? string.Empty, apiEndpoint ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Common.LogDebug($"HLTB auth cache hit (snapshot) endpoint='{apiEndpoint}' ttlMs={(int)Math.Max(0, (snapshotExpiry - DateTime.UtcNow).TotalMilliseconds)}");
                    }
                    catch { }
                    return new Dictionary<string, string>(snapshotHeaders, StringComparer.Ordinal);
                }

                // Re-check under lock to avoid race with a concurrent writer
                lock (AuthTokenSync)
                {
                    if (!string.IsNullOrEmpty(CachedAuthToken)
                        && DateTime.UtcNow < CachedAuthTokenExpiry
                        && CachedAuthHeaderParts != null
                        && string.Equals(CachedAuthEndpoint ?? string.Empty, apiEndpoint ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            Common.LogDebug($"HLTB auth cache hit (lock) endpoint='{apiEndpoint}' ttlMs={(int)Math.Max(0, (CachedAuthTokenExpiry - DateTime.UtcNow).TotalMilliseconds)}");
                        }
                        catch { }
                        return new Dictionary<string, string>(CachedAuthHeaderParts, StringComparer.Ordinal);
                    }
                }

                try { Common.LogDebug($"HLTB auth cache miss endpoint='{apiEndpoint}'"); } catch { }

                await WaitForSearchBackoffAsync(apiEndpoint, CancellationToken.None).ConfigureAwait(false);

                List<HttpHeader> headers = new List<HttpHeader>
                {
                    new HttpHeader { Key = "Referer", Value = UrlBase }
                };
                string url = $"{UrlBase}{apiEndpoint}/init?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                string response = null;
                try
                {
                    using (var cts = new CancellationTokenSource(ScriptDownloadTimeoutMs))
                    using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        try { request.Headers.Add("Referer", UrlBase); } catch { }

                        await WaitForHttpRateLimitAsync("GET auth init", url, CancellationToken.None).ConfigureAwait(false);
                        using (var resp = await httpClient.SendAsync(request, cts.Token).ConfigureAwait(false))
                        {
                            int authStatusCode = (int)resp.StatusCode;
                            response = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (LooksLikeSearchRateLimit(response, authStatusCode))
                            {
                                MarkAuthInitRateLimited(apiEndpoint, response, authStatusCode);
                                return null;
                            }

                            if (!resp.IsSuccessStatusCode)
                            {
                                try { Logger.Warn($"HLTB search: auth init HTTP {authStatusCode} for endpoint='{apiEndpoint}' url={url}"); } catch { }
                                return null;
                            }
                        }
                    }
                }
                catch (TaskCanceledException)
                {
                    try { Logger.Warn($"HLTB search: auth init timeout ({ScriptDownloadTimeoutMs}ms) for endpoint='{apiEndpoint}' url={url}"); } catch { }
                    return null;
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                    return null;
                }

                Dictionary<string, string> headerParts;
                if (TryParseAndCacheAuthInitResponse(response, apiEndpoint, out headerParts))
                {
                    return headerParts;
                }

                if (LooksLikeClientChallenge(response) || !LooksLikeJson(response))
                {
                    try { Logger.Warn($"HLTB search: auth init non-JSON/challenge for endpoint='{apiEndpoint}'; trying WebView fallback"); } catch { }
                    Common.LogDebug($"HLTB search: auth init HTTP preview='{SafeStr(response)}'");

                    (string webViewBody, int webViewStatus) = await FetchAuthInitViaWebViewAsync(url).ConfigureAwait(false);
                    if (LooksLikeSearchRateLimit(webViewBody, webViewStatus))
                    {
                        MarkAuthInitRateLimited(apiEndpoint, webViewBody, webViewStatus);
                        return null;
                    }

                    if (TryParseAndCacheAuthInitResponse(webViewBody, apiEndpoint, out headerParts))
                    {
                        try { Logger.Info($"HLTB search: auth init ok via WebView fallback endpoint='{apiEndpoint}'"); } catch { }
                        return headerParts;
                    }

                    try { Logger.Warn($"HLTB search: auth init WebView fallback failed for endpoint='{apiEndpoint}' status={webViewStatus}"); } catch { }
                    NotifyClientChallengeOnce();
                    return null;
                }

                try { Logger.Warn($"HLTB search: auth init response missing token for endpoint='{apiEndpoint}'"); } catch { }
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
            }
            return null;
        }

        /// <summary>
        /// Returns whether the payload looks like a HowLongToBeat / Fingerprint Client Challenge page.
        /// </summary>
        private static bool LooksLikeClientChallenge(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            return text.IndexOf("Client Challenge", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("/_fs-ch-", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Returns whether the payload or HTTP status indicates HowLongToBeat rate limiting.
        /// </summary>
        /// <param name="text">Response body or WebView wrapper text.</param>
        /// <param name="statusCode">HTTP status code when known; <c>0</c> when unavailable.</param>
        /// <returns>True for HTTP 429 or a <c>Too many requests</c> body.</returns>
        private static bool LooksLikeSearchRateLimit(string text, int statusCode)
        {
            if (statusCode == 429)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(text) || LooksLikeClientChallenge(text))
            {
                return false;
            }

            if (text.IndexOf("Too many requests", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            // Search result JSON can theoretically mention the phrase; require an error marker or a non-result payload.
            if (LooksLikeJson(text)
                && text.IndexOf("\"error\"", StringComparison.OrdinalIgnoreCase) < 0
                && text.IndexOf("\"data\"", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Records an auth-init rate-limit as HTTP 429 backoff without treating it as a Client Challenge.
        /// </summary>
        private void MarkAuthInitRateLimited(string apiEndpoint, string body, int statusCode)
        {
            RegisterSearch429Backoff("auth init", null);
            try { Logger.Warn($"HLTB search: auth init rate-limited endpoint='{apiEndpoint}' status={statusCode} preview='{SafeStr(body)}'"); } catch { }
        }

        /// <summary>
        /// Remembers that a search or auth-init WebView fallback ran, so later dual-name queries stay sequential.
        /// </summary>
        private void MarkSearchWebViewFallbackUsed()
        {
            _searchWebViewFallbackSeen = true;
        }

        /// <summary>
        /// Returns true when <paramref name="bytes"/> match common image signatures (JPEG/PNG/GIF/WEBP/BMP).
        /// </summary>
        public static bool LooksLikeImageBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4)
            {
                return false;
            }

            // JPEG
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                return true;
            }

            // PNG
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                return true;
            }

            // GIF
            if (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
            {
                return true;
            }

            // BMP
            if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                return true;
            }

            // WEBP (RIFF....WEBP)
            if (bytes.Length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            {
                return true;
            }

            return false;
        }

        #region Session cover bytes cache

        private const int CoverCacheMaxEntries = 48;
        private const long CoverCacheMaxTotalBytes = 12L * 1024 * 1024;

        private static readonly ConcurrentDictionary<string, byte[]> CoverBytesSessionCache =
            new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        private static readonly object CoverBytesSessionCacheLock = new object();
        private static long CoverBytesSessionCacheTotalBytes;

        /// <summary>
        /// Tries to get previously fetched image bytes for a cover URL (current Playnite session).
        /// </summary>
        /// <param name="imageUrl">Remote cover URL.</param>
        /// <param name="bytes">Cached image bytes when found.</param>
        /// <returns>True when a validated image payload is available.</returns>
        public static bool TryGetCachedCoverBytes(string imageUrl, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                return false;
            }

            byte[] cached;
            if (!CoverBytesSessionCache.TryGetValue(imageUrl, out cached) || cached == null || cached.Length == 0)
            {
                return false;
            }

            if (!LooksLikeImageBytes(cached))
            {
                return false;
            }

            bytes = cached;
            return true;
        }

        /// <summary>
        /// Stores validated image bytes for a cover URL for the current Playnite session (bounded).
        /// </summary>
        /// <param name="imageUrl">Remote cover URL.</param>
        /// <param name="bytes">Image bytes to cache.</param>
        public static void CacheCoverBytes(string imageUrl, byte[] bytes)
        {
            if (string.IsNullOrWhiteSpace(imageUrl) || bytes == null || bytes.Length == 0 || !LooksLikeImageBytes(bytes))
            {
                return;
            }

            lock (CoverBytesSessionCacheLock)
            {
                byte[] existing;
                if (CoverBytesSessionCache.TryGetValue(imageUrl, out existing) && existing != null)
                {
                    CoverBytesSessionCacheTotalBytes -= existing.Length;
                }

                while ((CoverBytesSessionCache.Count >= CoverCacheMaxEntries
                    || CoverBytesSessionCacheTotalBytes + bytes.Length > CoverCacheMaxTotalBytes)
                    && CoverBytesSessionCache.Count > 0)
                {
                    string keyToRemove = null;
                    foreach (string key in CoverBytesSessionCache.Keys)
                    {
                        keyToRemove = key;
                        break;
                    }

                    if (keyToRemove == null)
                    {
                        break;
                    }

                    byte[] removed;
                    if (CoverBytesSessionCache.TryRemove(keyToRemove, out removed) && removed != null)
                    {
                        CoverBytesSessionCacheTotalBytes -= removed.Length;
                    }
                }

                CoverBytesSessionCache[imageUrl] = bytes;
                CoverBytesSessionCacheTotalBytes += bytes.Length;
                if (CoverBytesSessionCacheTotalBytes < 0)
                {
                    CoverBytesSessionCacheTotalBytes = 0;
                }
            }
        }

        #endregion

        /// <summary>
        /// Returns true when payload looks like HTML or an HLTB Client Challenge page (not an image).
        /// </summary>
        public static bool LooksLikeHtmlOrChallengeBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
            {
                return false;
            }

            if (LooksLikeImageBytes(bytes))
            {
                return false;
            }

            int sampleLen = Math.Min(bytes.Length, 512);
            string sample;
            try
            {
                sample = Encoding.UTF8.GetString(bytes, 0, sampleLen);
            }
            catch
            {
                return bytes[0] == (byte)'<' || bytes[0] == 0x3C;
            }

            if (LooksLikeClientChallenge(sample))
            {
                return true;
            }

            string trimmed = sample.TrimStart();
            return trimmed.StartsWith("<", StringComparison.Ordinal)
                || trimmed.StartsWith("<!", StringComparison.OrdinalIgnoreCase)
                || trimmed.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Downloads cover bytes with stored HLTB session cookies (HttpClient). Returns null when payload is missing or non-image.
        /// </summary>
        public async Task<byte[]> TryDownloadCoverBytesWithCookiesAsync(string imageUrl, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                return null;
            }

            try
            {
                List<HttpCookie> cookies = CookiesTools.GetStoredCookies();
                using (Stream stream = await Web.DownloadFileStream(imageUrl, cookies).ConfigureAwait(false))
                {
                    if (stream == null)
                    {
                        return null;
                    }

                    using (MemoryStream ms = new MemoryStream())
                    {
                        await stream.CopyToAsync(ms).ConfigureAwait(false);
                        if (cancellationToken.IsCancellationRequested)
                        {
                            return null;
                        }

                        byte[] bytes = ms.ToArray();
                        if (!LooksLikeImageBytes(bytes) || LooksLikeHtmlOrChallengeBytes(bytes))
                        {
                            return null;
                        }

                        return bytes;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                return null;
            }
        }

        /// <summary>
        /// Downloads a remote HLTB cover via offscreen WebView (homepage challenge then <c>fetch</c>), returning raw image bytes or null.
        /// </summary>
        public async Task<byte[]> FetchCoverBytesViaWebViewAsync(string imageUrl)
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                return null;
            }

            List<HttpCookie> cookies = CookiesTools.GetStoredCookies() ?? new List<HttpCookie>();
            string fetchUrl = imageUrl;
            try
            {
                if (imageUrl.StartsWith(UrlBase, StringComparison.OrdinalIgnoreCase))
                {
                    fetchUrl = imageUrl.Substring(UrlBase.Length);
                    if (!fetchUrl.StartsWith("/", StringComparison.Ordinal))
                    {
                        fetchUrl = "/" + fetchUrl;
                    }
                }
            }
            catch { }

            string fetchScript =
                "(async function(){" +
                "try{" +
                "var r=await fetch(" + Serialization.ToJson(fetchUrl) + ",{credentials:'include'});" +
                "var ct=(r.headers.get('content-type')||'').toLowerCase();" +
                "var buf=await r.arrayBuffer();" +
                "var u=new Uint8Array(buf);" +
                "if(ct.indexOf('text/html')>=0||(u.length>0&&u[0]===0x3c)){return 'ERROR:challenge';}" +
                "var s='';for(var i=0;i<u.length;i++){s+=String.fromCharCode(u[i]);}" +
                "return btoa(s);" +
                "}catch(e){return 'ERROR:'+e;}" +
                "})()";

            // Leave UserAgent unset to avoid Playnite OffscreenWebView DevTools async-void race on Dispose.
            WebViewSettings webViewSettings = new WebViewSettings
            {
                JavaScriptEnabled = true
            };

            using (IWebView webView = API.Instance.WebViews.CreateOffscreenView(webViewSettings))
            {
                cookies.ForEach(x =>
                {
                    try
                    {
                        string domain = x.Domain != null && x.Domain.StartsWith(".") ? x.Domain.Substring(1) : x.Domain;
                        webView.SetCookies("https://" + domain, x);
                    }
                    catch { }
                });

                webView.NavigateAndWait(UrlBase);
                Common.LogDebug("HLTB cover: WebView navigated homepage for challenge");
                await Task.Delay(500).ConfigureAwait(false);

                JavaScriptEvaluationResult js = await webView.EvaluateScriptAsync(fetchScript).ConfigureAwait(false);
                string body = js != null && js.Success && js.Result != null ? js.Result.ToString() : null;
                PersistHltbWebViewCookies(webView.GetCookies(), "cover WebView fetch");

                if (string.IsNullOrEmpty(body) || body.StartsWith("ERROR:", StringComparison.Ordinal))
                {
                    try { Logger.Warn($"HLTB cover: WebView fetch failed preview='{(body == null ? "" : (body.Length > 80 ? body.Substring(0, 80) : body))}'"); } catch { }
                    return null;
                }

                try
                {
                    byte[] decoded = Convert.FromBase64String(body);
                    if (LooksLikeHtmlOrChallengeBytes(decoded) || !LooksLikeImageBytes(decoded))
                    {
                        try { Logger.Warn($"HLTB cover: WebView payload still non-image len={decoded?.Length ?? 0}"); } catch { }
                        return null;
                    }

                    try { Logger.Info($"HLTB cover: WebView fetch ok len={decoded.Length}"); } catch { }
                    return decoded;
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                    return null;
                }
            }
        }

        /// <summary>
        /// Parses auth-init JSON and stores token headers in the short-lived cache when valid.
        /// </summary>
        private bool TryParseAndCacheAuthInitResponse(string response, string apiEndpoint, out Dictionary<string, string> headerParts)
        {
            headerParts = null;
            if (!LooksLikeJson(response))
            {
                return false;
            }

            try
            {
                if (response.IndexOf("Access Denied", StringComparison.OrdinalIgnoreCase) >= 0
                    && response.IndexOf("token", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return false;
                }

                Dictionary<string, string> data = Serialization.FromJson<Dictionary<string, string>>(response);
                if (data == null || !data.TryGetValue("token", out string token) || string.IsNullOrWhiteSpace(token))
                {
                    return false;
                }

                data.TryGetValue("hpKey", out string hpKey);
                data.TryGetValue("hpVal", out string hpVal);

                headerParts = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    { "Token", token },
                    { "Hpkey", hpKey ?? string.Empty },
                    { "Hpval", hpVal ?? string.Empty }
                };

                lock (AuthTokenSync)
                {
                    CachedAuthToken = token;
                    CachedAuthTokenExpiry = DateTime.UtcNow.AddSeconds(90);
                    CachedAuthEndpoint = apiEndpoint;
                    CachedAuthHeaderParts = headerParts;
                }

                try { Common.LogDebug($"HLTB auth cache store endpoint='{apiEndpoint}' ttlSec=90 hasHp={(string.IsNullOrEmpty(hpKey) ? 0 : 1)}"); } catch { }
                PersistSearchApiEndpoint(apiEndpoint);
                return true;
            }
            catch (Exception ex)
            {
                Common.LogDebug($"HLTB search: auth init JSON parse failed endpoint='{apiEndpoint}' preview='{SafeStr(response)}'");
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                return false;
            }
        }

        /// <summary>
        /// Loads auth-init JSON from an offscreen WebView by opening the HLTB homepage (challenge), then calling <c>fetch</c> same-origin.
        /// Direct navigation to <c>/api/.../init</c> returns Access Denied; in-page fetch matches browser search.
        /// </summary>
        /// <param name="url">Absolute auth-init URL.</param>
        /// <returns>Tuple of response body and HTTP status code (<c>0</c> when unavailable).</returns>
        private async Task<(string body, int statusCode)> FetchAuthInitViaWebViewAsync(string url)
        {
            MarkSearchWebViewFallbackUsed();
            List<HttpCookie> cookies = CookiesTools.GetStoredCookies() ?? new List<HttpCookie>();
            string initPath = url;
            try
            {
                if (url.StartsWith(UrlBase, StringComparison.OrdinalIgnoreCase))
                {
                    initPath = url.Substring(UrlBase.Length);
                    if (!initPath.StartsWith("/", StringComparison.Ordinal))
                    {
                        initPath = "/" + initPath;
                    }
                }
            }
            catch { }

            string fetchScript =
                "(async function(){" +
                "try{" +
                "var r=await fetch(" + Serialization.ToJson(initPath) + ",{credentials:'include',headers:{'Accept':'application/json'}});" +
                "return 'HTTP:'+r.status+':'+(await r.text());" +
                "}catch(e){return 'ERROR:'+e;}" +
                "})()";

            // Leave UserAgent unset to avoid Playnite OffscreenWebView DevTools async-void race on Dispose.
            WebViewSettings webViewSettings = new WebViewSettings
            {
                JavaScriptEnabled = true
            };

            using (IWebView webView = API.Instance.WebViews.CreateOffscreenView(webViewSettings))
            {
                cookies.ForEach(x =>
                {
                    try
                    {
                        string domain = x.Domain != null && x.Domain.StartsWith(".") ? x.Domain.Substring(1) : x.Domain;
                        webView.SetCookies("https://" + domain, x);
                    }
                    catch { }
                });

                webView.NavigateAndWait(UrlBase);
                Common.LogDebug("HLTB search: auth init WebView navigated to homepage for challenge");

                // Allow Fingerprint / challenge scripts to settle.
                for (int i = 0; i < 20; i++)
                {
                    try
                    {
                        JavaScriptEvaluationResult probe = await webView.EvaluateScriptAsync(
                            "(function(){var t=document.title||'';var h=document.documentElement?document.documentElement.innerHTML:'';" +
                            "return {title:t, challenge:t.indexOf('Client Challenge')>=0||h.indexOf('/_fs-ch-')>=0};})()").ConfigureAwait(false);

                        if (probe != null && probe.Success && probe.Result != null)
                        {
                            string probeJson = Serialization.ToJson(probe.Result);
                            if (probeJson.IndexOf("\"challenge\":false", StringComparison.OrdinalIgnoreCase) >= 0
                                || probeJson.IndexOf("challenge\":false", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                break;
                            }

                            Common.LogDebug($"HLTB search: auth init WebView still challenging probe={SafeStr(probeJson)}");
                        }
                    }
                    catch { }

                    await Task.Delay(500).ConfigureAwait(false);
                }

                JavaScriptEvaluationResult js = await webView.EvaluateScriptAsync(fetchScript).ConfigureAwait(false);
                string raw = js != null && js.Success && js.Result != null ? js.Result.ToString() : null;
                (string body, int statusCode) parsed = ParseWebViewHttpResponse(raw);
                Common.LogDebug($"HLTB search: auth init WebView fetch status={parsed.statusCode} responseLen={parsed.body?.Length ?? 0} preview='{SafeStr(parsed.body)}'");

                PersistHltbWebViewCookies(webView.GetCookies(), "auth init WebView fetch");
                return parsed;
            }
        }

        /// <summary>
        /// Persists only HowLongToBeat-domain cookies from a WebView jar (avoids polluting the store with third-party cookies).
        /// </summary>
        private void PersistHltbWebViewCookies(List<HttpCookie> refreshed, string context)
        {
            if (refreshed == null || refreshed.Count == 0)
            {
                return;
            }

            List<HttpCookie> filtered = refreshed
                .Where(c => c != null
                    && !string.IsNullOrEmpty(c.Domain)
                    && c.Domain.IndexOf("howlongtobeat", StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            if (filtered.Count == 0)
            {
                return;
            }

            CookiesTools.SetStoredCookies(filtered);
            LogCookieSummary(context, filtered);
        }

        /// <summary>
        /// Performs auth-init + search POST in one offscreen WebView session (token bound to the same browser context).
        /// </summary>
        /// <param name="searchEndpoint">Relative search API path.</param>
        /// <param name="serializedBody">JSON search payload.</param>
        /// <returns>Tuple of response body and HTTP status code (<c>0</c> when unavailable).</returns>
        private async Task<(string body, int statusCode)> PostSearchViaWebViewAsync(string searchEndpoint, string serializedBody)
        {
            MarkSearchWebViewFallbackUsed();
            List<HttpCookie> cookies = CookiesTools.GetStoredCookies() ?? new List<HttpCookie>();
            string endpoint = searchEndpoint ?? SearchEndPoint;
            if (!endpoint.StartsWith("/", StringComparison.Ordinal))
            {
                endpoint = "/" + endpoint;
            }

            string initPath = endpoint + "/init?t=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Rebuild body with hp fields from a fresh init inside the WebView when possible.
            string bodyTemplate = serializedBody ?? "{}";

            string combinedScript =
                "(async function(){" +
                "try{" +
                "var init=await fetch(" + Serialization.ToJson(initPath) + ",{credentials:'include',headers:{'Accept':'application/json'}});" +
                "var initText=await init.text();" +
                "if(init.status===429){return 'HTTP:429:'+initText;}" +
                "var auth=null; try{auth=JSON.parse(initText);}catch(e){return 'HTTP:'+init.status+':'+initText;}" +
                "if(!auth||!auth.token){return 'HTTP:'+init.status+':'+initText;}" +
                "var headers={'Accept':'application/json','Content-Type':'application/json','x-auth-token':auth.token};" +
                "var bodyObj=null; try{bodyObj=JSON.parse(" + Serialization.ToJson(bodyTemplate) + ");}catch(e){bodyObj={};}" +
                "if(auth.hpKey&&auth.hpVal){headers['x-hp-key']=auth.hpKey;headers['x-hp-val']=auth.hpVal;bodyObj[auth.hpKey]=auth.hpVal;}" +
                "var r=await fetch(" + Serialization.ToJson(endpoint) + ",{method:'POST',credentials:'include',headers:headers,body:JSON.stringify(bodyObj)});" +
                "return 'HTTP:'+r.status+':'+(await r.text());" +
                "}catch(e){return 'ERROR:'+e;}" +
                "})()";

            // Leave UserAgent unset to avoid Playnite OffscreenWebView DevTools async-void race on Dispose.
            WebViewSettings webViewSettings = new WebViewSettings
            {
                JavaScriptEnabled = true
            };

            using (IWebView webView = API.Instance.WebViews.CreateOffscreenView(webViewSettings))
            {
                cookies.ForEach(x =>
                {
                    try
                    {
                        string domain = x.Domain != null && x.Domain.StartsWith(".") ? x.Domain.Substring(1) : x.Domain;
                        webView.SetCookies("https://" + domain, x);
                    }
                    catch { }
                });

                webView.NavigateAndWait(UrlBase);
                Common.LogDebug($"HLTB search: WebView POST navigated homepage endpoint='{endpoint}'");
                await Task.Delay(500).ConfigureAwait(false);

                JavaScriptEvaluationResult js = await webView.EvaluateScriptAsync(combinedScript).ConfigureAwait(false);
                string raw = js != null && js.Success && js.Result != null ? js.Result.ToString() : null;
                (string body, int statusCode) parsed = ParseWebViewHttpResponse(raw);
                Common.LogDebug($"HLTB search: WebView POST status={parsed.statusCode} responseLen={parsed.body?.Length ?? 0} preview='{SafeStr(parsed.body)}'");
                PersistHltbWebViewCookies(webView.GetCookies(), "search WebView POST");
                return parsed;
            }
        }

        /// <summary>
        /// Parses a WebView fetch wrapper result formatted as <c>HTTP:&lt;status&gt;:&lt;body&gt;</c>.
        /// </summary>
        /// <param name="raw">Raw string returned by the evaluated JavaScript wrapper.</param>
        /// <returns>Tuple of response body and HTTP status code (<c>0</c> when unavailable).</returns>
        private static (string body, int statusCode) ParseWebViewHttpResponse(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw.StartsWith("ERROR:", StringComparison.Ordinal))
            {
                return (raw, 0);
            }

            if (raw.StartsWith("HTTP:", StringComparison.Ordinal))
            {
                int sep = raw.IndexOf(':', 5);
                if (sep > 5 && int.TryParse(raw.Substring(5, sep - 5), out int statusCode))
                {
                    return (raw.Substring(sep + 1), statusCode);
                }
            }

            return (raw, 0);
        }

        /// <summary>
        /// POSTs a JSON payload via an offscreen WebView <c>fetch</c> (same-origin cookies after homepage challenge).
        /// </summary>
        /// <param name="endpoint">Relative API path (for example <c>/api/submit</c>).</param>
        /// <param name="serializedBody">JSON request payload.</param>
        /// <param name="referer">Referer URL sent with the request.</param>
        /// <param name="logContext">Prefix used for diagnostic log messages.</param>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <returns>Tuple containing the response body (or <c>null</c> / <c>ERROR:…</c>) and HTTP status code (<c>0</c> when unavailable).</returns>
        private async Task<(string body, int statusCode)> PostJsonViaWebViewAsync(
            string endpoint,
            string serializedBody,
            string referer,
            string logContext,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Common.LogDebug($"{logContext}: WebView POST skipped (canceled before start)");
                return (string.Empty, 0);
            }

            List<HttpCookie> cookies = CookiesTools.GetStoredCookies() ?? new List<HttpCookie>();
            string targetEndpoint = string.IsNullOrWhiteSpace(endpoint) ? "/" : endpoint;
            if (!targetEndpoint.StartsWith("/", StringComparison.Ordinal))
            {
                targetEndpoint = "/" + targetEndpoint;
            }

            string bodyJson = serializedBody ?? "{}";
            string refererUrl = string.IsNullOrWhiteSpace(referer) ? UrlBase + "/" : referer;

            string fetchScript =
                "(async function(){" +
                "try{" +
                "var headers={'Accept':'application/json','Content-Type':'application/json'," +
                "'Origin':" + Serialization.ToJson(UrlBase) + "," +
                "'Referer':" + Serialization.ToJson(refererUrl) + "};" +
                "var r=await fetch(" + Serialization.ToJson(targetEndpoint) + ",{method:'POST',credentials:'include',headers:headers,body:" + Serialization.ToJson(bodyJson) + "});" +
                "return 'HTTP:'+r.status+':'+(await r.text());" +
                "}catch(e){return 'ERROR:'+e;}" +
                "})()";

            // Leave UserAgent unset to avoid Playnite OffscreenWebView DevTools async-void race on Dispose.
            WebViewSettings webViewSettings = new WebViewSettings
            {
                JavaScriptEnabled = true
            };

            using (IWebView webView = API.Instance.WebViews.CreateOffscreenView(webViewSettings))
            {
                cookies.ForEach(x =>
                {
                    try
                    {
                        string domain = x.Domain != null && x.Domain.StartsWith(".") ? x.Domain.Substring(1) : x.Domain;
                        webView.SetCookies("https://" + domain, x);
                    }
                    catch { }
                });

                if (cancellationToken.IsCancellationRequested)
                {
                    Common.LogDebug($"{logContext}: WebView POST canceled before navigation");
                    return (string.Empty, 0);
                }

                webView.NavigateAndWait(UrlBase);
                Common.LogDebug($"{logContext}: WebView POST navigated homepage endpoint='{targetEndpoint}'");

                if (cancellationToken.IsCancellationRequested)
                {
                    Common.LogDebug($"{logContext}: WebView POST canceled after navigation");
                    return (string.Empty, 0);
                }

                try
                {
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    Common.LogDebug($"{logContext}: WebView POST canceled during post-navigation wait");
                    return (string.Empty, 0);
                }

                JavaScriptEvaluationResult js;
                using (CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    Task<JavaScriptEvaluationResult> evalTask = webView.EvaluateScriptAsync(fetchScript);
                    Task delayCancel = Task.Delay(Timeout.Infinite, waitCts.Token);
                    Task completed = await Task.WhenAny(evalTask, delayCancel).ConfigureAwait(false);
                    waitCts.Cancel();
                    if (completed != evalTask)
                    {
                        _ = evalTask.ContinueWith(
                            t => { var _ = t.Exception; },
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                        Common.LogDebug($"{logContext}: WebView POST canceled while waiting for script evaluation");
                        return (string.Empty, 0);
                    }

                    js = await evalTask.ConfigureAwait(false);
                }

                string raw = js != null && js.Success && js.Result != null ? js.Result.ToString() : null;
                (string body, int statusCode) = ParseWebViewHttpResponse(raw);
                Common.LogDebug($"{logContext}: WebView POST status={statusCode} responseLen={body?.Length ?? 0} preview='{SafeStr(body)}'");
                if (!cancellationToken.IsCancellationRequested)
                {
                    PersistHltbWebViewCookies(webView.GetCookies(), $"{logContext} WebView POST");
                }

                return (body, statusCode);
            }
        }

        /// <summary>
        /// POSTs profile submit payload via an offscreen WebView <c>fetch</c> (same-origin cookies after homepage challenge).
        /// </summary>
        /// <param name="serializedBody">JSON <see cref="EditData"/> payload.</param>
        /// <param name="referer">Submit or edit referer URL.</param>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <returns>Tuple containing the response body (or <c>null</c> / <c>ERROR:…</c>) and HTTP status code (<c>0</c> when unavailable).</returns>
        private Task<(string body, int statusCode)> PostSubmitViaWebViewAsync(string serializedBody, string referer, CancellationToken cancellationToken = default(CancellationToken))
        {
            string refererUrl = string.IsNullOrWhiteSpace(referer) ? UrlBase + "/submit" : referer;
            return PostJsonViaWebViewAsync("/api/submit", serializedBody, refererUrl, "ApiSubmitData", cancellationToken);
        }

        /// <summary>
        /// Shows a throttled error notification when HowLongToBeat returns a Client Challenge page.
        /// </summary>
        internal void NotifyClientChallengeOnce()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                lock (_clientChallengeNotifySync)
                {
                    if (now - _lastClientChallengeNotifyUtc < ClientChallengeNotifyCooldown)
                    {
                        return;
                    }

                    _lastClientChallengeNotifyUtc = now;
                }

                API.Instance.Notifications.Add(new NotificationMessage(
                    $"{PluginDatabase.PluginName}-ClientChallenge",
                    PluginDatabase.PluginName + Environment.NewLine + ResourceProvider.GetString("LOCHowLongToBeatErrorClientChallenge"),
                    NotificationType.Error,
                    () => PluginDatabase.Plugin.OpenSettingsView()
                ));
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, false, PluginDatabase.PluginName);
            }
        }

        /// <summary>
        /// Clears the short-lived search auth token cache so the next call re-inits (HTTP then WebView fallback).
        /// </summary>
        private void ClearCachedAuthToken(string reason)
        {
            lock (AuthTokenSync)
            {
                CachedAuthToken = null;
                CachedAuthHeaderParts = null;
                CachedAuthEndpoint = null;
                CachedAuthTokenExpiry = DateTime.MinValue;
            }

            try { Common.LogDebug($"HLTB auth cache cleared reason='{reason}'"); } catch { }
        }


        /// <summary>
        /// Searches for games on HowLongToBeat by name and platform.
        /// </summary>
        /// <param name="name">Game name to search for.</param>
        /// <param name="platform">Optional platform filter.</param>
        /// <returns>Returns a list of <see cref="HltbDataUser"/> matching the search.</returns>
        private async Task<List<HltbDataUser>> Search(string name, string platform = "")
        {
            var outcome = await SearchWithOutcomeAsync(name, platform, CancellationToken.None).ConfigureAwait(false);
            return outcome.Items;
        }

        /// <summary>
        /// Searches for games on HowLongToBeat by name and platform and returns the API outcome status.
        /// </summary>
        private async Task<(List<HltbDataUser> Items, ApiSearchOutcomeStatus Status)> SearchWithOutcomeAsync(string name, string platform, CancellationToken cancellationToken)
        {
            try
            {
                ApiSearchOutcome apiOutcome = await ApiSearchCoreAsync(name, platform, cancellationToken).ConfigureAwait(false);
                ApiSearchOutcomeStatus outcomeStatus = apiOutcome?.Status ?? ApiSearchOutcomeStatus.Error;
                SearchResult searchResult = apiOutcome?.Result;

                if (outcomeStatus == ApiSearchOutcomeStatus.RateLimited ||
                    outcomeStatus == ApiSearchOutcomeStatus.ClientChallenge ||
                    outcomeStatus == ApiSearchOutcomeStatus.Canceled)
                {
                    return (new List<HltbDataUser>(), outcomeStatus);
                }

                List<HltbDataUser> search = searchResult?.Data?.Select(x =>
                    new HltbDataUser
                    {
                        Name = x.GameName,
                        Id = x.GameId.ToString(),
                        UrlImg = string.Format(UrlGameImg, x.GameImage),
                        Url = string.Format(UrlGame, x.GameId),
                        Platform = x.ProfilePlatform,
                        GameType = x.GameType.IsEqual("game") ? GameType.Game : x.GameType.IsEqual("multi") ? GameType.Multi : GameType.Compil,
                        GameHltbData = new HltbData
                        {
                            GameType = x.GameType.IsEqual("game") ? GameType.Game : x.GameType.IsEqual("multi") ? GameType.Multi : GameType.Compil,
                            MainStoryClassic = x.CompMain,
                            MainExtraClassic = x.CompPlus,
                            CompletionistClassic = x.Comp100,
                            SoloClassic = x.CompAll,
                            CoOpClassic = x.InvestedCo,
                            VsClassic = x.InvestedMp
                        },
                        NeedsDetails = !((x.CompMain > 0) || (x.CompAll > 0) || (x.CompPlus > 0) || (x.Comp100 > 0))
                    }
                )?.ToList() ?? new List<HltbDataUser>();

                if (search.Count != 0)
                {
                    try
                    {
                        int target = ConcurrencyController?.TargetConcurrency ?? MaxParallelGameDataDownloads;
                        await AdjustSemaphoreLimit(DynamicSemaphore, () => CurrentSemaphoreLimit, l => CurrentSemaphoreLimit = l, target, ConcurrencySync, "Search", cancellationToken).ConfigureAwait(false);
                    }
                    catch { }

                    var tasks = search.Select(async x =>
                    {
                        bool acquiredGameSemaphore = false;
                        try
                        {
                            try
                            {
                                try
                                {
                                    int targetGameLog = ConcurrencyController?.TargetConcurrency ?? MaxParallelGameDataDownloads;
                                    int availableGameLog = DynamicSemaphore?.CurrentCount ?? 0;
                                    int inFlightGameLog = Math.Max(0, targetGameLog - availableGameLog);
                                    Common.LogDebug($"Search: waiting semaphore for id={x.Id} target={targetGameLog} currentLimit={CurrentSemaphoreLimit} available={availableGameLog} inFlight={inFlightGameLog}");
                                }
                                catch { }
                                var acquired = await DynamicSemaphore.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                                if (!acquired)
                                {
                                    Logger.Warn($"Search: timeout waiting for game data semaphore for id={x.Id}");
                                    return;
                                }
                                acquiredGameSemaphore = true;
                                try
                                {
                                    int targetGameLog = ConcurrencyController?.TargetConcurrency ?? MaxParallelGameDataDownloads;
                                    int availableGameLog = DynamicSemaphore?.CurrentCount ?? 0;
                                    int inFlightGameLog = Math.Max(0, targetGameLog - availableGameLog);
                                    Common.LogDebug($"Search: acquired semaphore for id={x.Id} target={targetGameLog} currentLimit={CurrentSemaphoreLimit} available={availableGameLog} inFlight={inFlightGameLog}");
                                }
                                catch { }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                return;
                            }
                            catch (Exception ex)
                            {
                                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                            }
                            try
                            {
                                try
                                {
                                    bool hasCoreTimes = (x.GameHltbData != null) && (
                                        (x.GameHltbData.MainStoryClassic > 0) ||
                                        (x.GameHltbData.MainStoryAverage > 0) ||
                                        (x.GameHltbData.MainStoryMedian > 0)
                                    );

                                    if (hasCoreTimes)
                                    {
                                        Common.LogDebug(string.Format("HLTB Search: skipping GetGamePageData for id={0} (search result already has times)", x.Id));
                                        x.NeedsDetails = false;
                                    }
                                    else
                                    {
                                        using (var ctsGame = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                                        {
                                            ctsGame.CancelAfter(GameDataDownloadTimeoutMs);
                                            try
                                            {
                                                x.GameHltbData = await GetGameData(x.Id, ctsGame.Token).ConfigureAwait(false);
                                                x.NeedsDetails = false;
                                            }
                                            catch (OperationCanceledException)
                                            {
                                                Logger.Warn($"Timeout {GameDataDownloadTimeoutMs}ms getting game data for {x.Id}");
                                                x.GameHltbData = null;
                                            }
                                        }
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Common.LogError(ex, false, false, PluginDatabase.PluginName);
                                    x.GameHltbData = null;
                                }
                            }
                            finally
                            {
                                if (acquiredGameSemaphore)
                                {
                                    try
                                    {
                                        DynamicSemaphore.Release();
                                    }
                                    catch { }
                                }
                                Common.LogDebug($"Search: released semaphore for id={x.Id}");
                            }
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, false, PluginDatabase.PluginName);
                        }
                    }).ToArray();

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    try
                    {
                        Common.LogDebug($"Search summary: persistentCacheHits={PersistentCacheHits}, inMemoryHits={InMemoryCacheHits}, pageFetches={PageFetches}");
                    }
                    catch { }
                }
                return (search, outcomeStatus);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (new List<HltbDataUser>(), ApiSearchOutcomeStatus.Canceled);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return (new List<HltbDataUser>(), ApiSearchOutcomeStatus.Error);
            }
        }

        /// <summary>
        /// Performs two search methods (normalized and original name) and merges results.
        /// </summary>
        /// <param name="name">Game name to search for.</param>
        /// <param name="platform">Optional platform filter.</param>
        /// <param name="includeExtendedTimes">When true, fetches page details for top candidates.</param>
        /// <returns>Returns a list of <see cref="HltbSearch"/> with match percentages.</returns>
        public async Task<List<HltbSearch>> SearchTwoMethod(string name, string platform = "", bool includeExtendedTimes = false)
        {
            HltbSearchBatchResult batchResult = await SearchTwoMethodWithStatusAsync(name, platform, includeExtendedTimes, CancellationToken.None).ConfigureAwait(false);
            return batchResult.Results;
        }

        /// <summary>
        /// Performs normalized and original-name searches while reporting HTTP 429 rate limits, Client Challenges, and cancellation.
        /// </summary>
        /// <param name="name">Game name to search for.</param>
        /// <param name="platform">Optional platform filter.</param>
        /// <param name="includeExtendedTimes">When true, fetches page details for top candidates.</param>
        /// <param name="cancellationToken">Caller cancellation token.</param>
        /// <returns>Merged results and terminal failure flags.</returns>
        internal async Task<HltbSearchBatchResult> SearchTwoMethodWithStatusAsync(string name, string platform = "", bool includeExtendedTimes = false, CancellationToken cancellationToken = default(CancellationToken))
        {
            HltbSearchBatchResult batchResult = new HltbSearchBatchResult();

            // Apply manual aliases (exact normalized match) to support paired releases (e.g. Pokemon versions).
            try
            {
                var settings = PluginDatabase?.PluginSettings;
                var userDataPath = PluginDatabase?.Plugin?.GetPluginUserDataPath();
                var aliased = GameNameAliases.ApplyAlias(name, settings, userDataPath);
                if (!string.IsNullOrEmpty(aliased) && !aliased.IsEqual(name))
                {
                    Common.LogDebug($"HLTB aliases: '{SafeStr(name)}' -> '{SafeStr(aliased)}'");
                    name = aliased;
                }
            }
            catch { }

            string normalized = PlayniteTools.NormalizeGameName(name, true, true);

            List<HltbDataUser> dataSearch = null;
            List<HltbDataUser> dataSearchNormalized = null;

            try
            {
                if (!string.IsNullOrEmpty(normalized) && !normalized.Equals(name, StringComparison.Ordinal))
                {
                    if (ShouldSerializeDualSearchQueries())
                    {
                        // Run sequentially during backoff or after a WebView fallback to avoid consuming double quota.
                        try
                        {
                            Common.LogDebug($"HLTB search: serializing original/normalized queries name='{SafeStr(name)}' backoff={IsSearchBackoffActive()} webViewFallback={_searchWebViewFallbackSeen}");
                        }
                        catch { }

                        var r1 = await SearchWithOutcomeAsync(name, platform, cancellationToken).ConfigureAwait(false);
                        dataSearch = r1.Items ?? new List<HltbDataUser>();
                        if (r1.Status == ApiSearchOutcomeStatus.RateLimited)
                        {
                            batchResult.RateLimited = true;
                        }
                        else if (r1.Status == ApiSearchOutcomeStatus.ClientChallenge)
                        {
                            batchResult.ClientChallenge = true;
                        }
                        else if (r1.Status == ApiSearchOutcomeStatus.Canceled)
                        {
                            batchResult.Canceled = true;
                        }
                        else
                        {
                            var r2 = await SearchWithOutcomeAsync(normalized, platform, cancellationToken).ConfigureAwait(false);
                            dataSearchNormalized = r2.Items ?? new List<HltbDataUser>();
                            batchResult.RateLimited = r2.Status == ApiSearchOutcomeStatus.RateLimited;
                            batchResult.ClientChallenge = r2.Status == ApiSearchOutcomeStatus.ClientChallenge;
                            batchResult.Canceled = r2.Status == ApiSearchOutcomeStatus.Canceled;
                        }
                    }
                    else
                    {
                        var t1 = SearchWithOutcomeAsync(name, platform, cancellationToken);
                        var t2 = SearchWithOutcomeAsync(normalized, platform, cancellationToken);
                        await Task.WhenAll(t1, t2).ConfigureAwait(false);
                        dataSearch = t1.Result.Items ?? new List<HltbDataUser>();
                        dataSearchNormalized = t2.Result.Items ?? new List<HltbDataUser>();
                        batchResult.RateLimited = t1.Result.Status == ApiSearchOutcomeStatus.RateLimited || t2.Result.Status == ApiSearchOutcomeStatus.RateLimited;
                        batchResult.ClientChallenge = t1.Result.Status == ApiSearchOutcomeStatus.ClientChallenge || t2.Result.Status == ApiSearchOutcomeStatus.ClientChallenge;
                        batchResult.Canceled = t1.Result.Status == ApiSearchOutcomeStatus.Canceled || t2.Result.Status == ApiSearchOutcomeStatus.Canceled;
                    }
                }
                else
                {
                    var r1 = await SearchWithOutcomeAsync(name, platform, cancellationToken).ConfigureAwait(false);
                    dataSearch = r1.Items ?? new List<HltbDataUser>();
                    dataSearchNormalized = new List<HltbDataUser>();
                    batchResult.RateLimited = r1.Status == ApiSearchOutcomeStatus.RateLimited;
                    batchResult.ClientChallenge = r1.Status == ApiSearchOutcomeStatus.ClientChallenge;
                    batchResult.Canceled = r1.Status == ApiSearchOutcomeStatus.Canceled;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                batchResult.Canceled = true;
                return batchResult;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
                dataSearch = dataSearch ?? new List<HltbDataUser>();
                dataSearchNormalized = dataSearchNormalized ?? new List<HltbDataUser>();
            }

            dataSearchNormalized = dataSearchNormalized ?? new List<HltbDataUser>();

            var dataSearchFinal = new List<HltbDataUser>();
            if (dataSearch != null)
            {
                dataSearchFinal.AddRange(dataSearch);
            }
            if (dataSearchNormalized != null)
            {
                dataSearchFinal.AddRange(dataSearchNormalized);
            }

            dataSearchFinal = dataSearchFinal.GroupBy(x => x.Id).Select(x => x.First()).ToList();

            string searchNameLower = (name ?? string.Empty).ToLower();
            var results = dataSearchFinal
                .Where(x => x != null)
                .Select(x => new HltbSearch
                {
                    MatchPercent = Fuzz.Ratio(searchNameLower, (x.Name ?? string.Empty).ToLower()),
                    Data = x
                })
                .OrderByDescending(x => x.MatchPercent)
                .ToList();

            if (includeExtendedTimes && !batchResult.RateLimited && !batchResult.ClientChallenge && !batchResult.Canceled)
            {
                try
                {
                    const int maxDetails = 20;
                    var targets = results
                        .Select(r => r?.Data)
                        .Where(x => x != null && !string.IsNullOrEmpty(x.Id))
                        .Take(maxDetails)
                        .ToList();

                    if (targets.Count > 0)
                    {
                        try
                        {
                            int target = ConcurrencyController?.TargetConcurrency ?? MaxParallelGameDataDownloads;
                            await AdjustSemaphoreLimit(DynamicSemaphore, () => CurrentSemaphoreLimit, l => CurrentSemaphoreLimit = l, target, ConcurrencySync, "SearchTwoMethod+Details", cancellationToken).ConfigureAwait(false);
                        }
                        catch { }

                        var tasks = targets.Select(async x =>
                        {
                            bool acquiredGameSemaphore = false;
                            try
                            {
                                var acquired = await DynamicSemaphore.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                                if (!acquired)
                                {
                                    return;
                                }
                                acquiredGameSemaphore = true;

                                using (var ctsGame = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                                {
                                    ctsGame.CancelAfter(GameDataDownloadTimeoutMs);
                                    try
                                    {
                                        var details = await GetGameData(x.Id, ctsGame.Token).ConfigureAwait(false);
                                        if (details != null)
                                        {
                                            x.GameHltbData = details;
                                            x.NeedsDetails = false;
                                        }
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        // Ignore timeout; keep basic search data
                                    }
                                    catch
                                    {
                                        // Ignore; keep basic search data
                                    }
                                }
                            }
                            finally
                            {
                                if (acquiredGameSemaphore)
                                {
                                    try { DynamicSemaphore.Release(); } catch { }
                                }
                            }
                        }).ToArray();

                        await Task.WhenAll(tasks).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort enrichment; never fail the whole search.
                }
            }

            batchResult.Results = results;
            return batchResult;
        }

        /// <summary>
        /// Parses an HTTP <c>Retry-After</c> header (delta-seconds or HTTP-date) and clamps it to <c>[1, maxSeconds]</c>.
        /// Returns <paramref name="defaultSeconds"/> when the header is missing, invalid, or in the past.
        /// </summary>
        internal static int ParseRetryAfterSeconds(string retryAfterHeader, int defaultSeconds, int maxSeconds, DateTime utcNow)
        {
            int safeDefault = Math.Max(1, Math.Min(maxSeconds, defaultSeconds));
            if (string.IsNullOrWhiteSpace(retryAfterHeader))
            {
                return safeDefault;
            }

            string trimmed = retryAfterHeader.Trim();
            if (int.TryParse(trimmed, out int parsedSeconds))
            {
                if (parsedSeconds <= 0)
                {
                    return 1;
                }

                return Math.Min(maxSeconds, parsedSeconds);
            }

            if (DateTimeOffset.TryParse(trimmed, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTimeOffset retryAt))
            {
                double deltaSeconds = Math.Ceiling((retryAt.UtcDateTime - utcNow).TotalSeconds);
                if (deltaSeconds <= 0)
                {
                    return 1;
                }

                return (int)Math.Min(maxSeconds, deltaSeconds);
            }

            return safeDefault;
        }

        /// <summary>
        /// Computes the search backoff delay in seconds using <c>Retry-After</c> when present,
        /// or progressive backoff (30s, 60s, 120s capped) otherwise.
        /// </summary>
        internal static int ComputeSearchBackoffSeconds(string retryAfterHeader, int consecutive429Count, DateTime utcNow)
        {
            int exponent = Math.Max(0, Math.Min(2, consecutive429Count - 1));
            int progressiveDefault = Math.Min(MaxSearchBackoffSeconds, DefaultSearchBackoffSeconds * (1 << exponent));
            return ParseRetryAfterSeconds(retryAfterHeader, progressiveDefault, MaxSearchBackoffSeconds, utcNow);
        }

        /// <summary>
        /// Determines whether an <see cref="ApiSearch"/> response is safe to store in <see cref="SearchCache"/>.
        /// Error responses (including HTTP 429, network failures, and Client Challenges) must never be cached.
        /// </summary>
        internal static bool ShouldCacheSearchResult(int statusCode, bool isChallenge, SearchResult searchResult)
        {
            return statusCode >= 200 && statusCode < 300 && !isChallenge && searchResult != null && searchResult.Data != null;
        }

        /// <summary>
        /// Returns the remaining global search backoff duration, or <see cref="TimeSpan.Zero"/> if no pause is active.
        /// </summary>
        internal TimeSpan GetSearchBackoffRemaining()
        {
            lock (BackoffSync)
            {
                TimeSpan remaining = SearchBackoffUntil - DateTime.UtcNow;
                return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
            }
        }

        /// <summary>
        /// Returns true when a global HTTP 429 search backoff pause is currently active.
        /// </summary>
        internal bool IsSearchBackoffActive()
        {
            return GetSearchBackoffRemaining() > TimeSpan.Zero;
        }

        /// <summary>
        /// Returns true when original and normalized searches must run sequentially.
        /// </summary>
        private bool ShouldSerializeDualSearchQueries()
        {
            return IsSearchBackoffActive() || _searchWebViewFallbackSeen;
        }

        /// <summary>
        /// Records an HTTP 429 response, lowers search concurrency,
        /// and extends the global pause on both search calls and <see cref="httpRateLimiter"/>.
        /// Concurrent 429 responses within the same active pause window do not inflate the consecutive counter.
        /// </summary>
        private int RegisterSearch429Backoff(string name, string retryAfterHeader)
        {
            DateTime nowUtc = DateTime.UtcNow;
            DateTime untilUtc;
            int backoffSeconds;
            int newLimit;
            int consecutiveCount;

            lock (BackoffSync)
            {
                bool alreadyPaused = nowUtc < SearchBackoffUntil;
                if (!alreadyPaused)
                {
                    _consecutiveSearch429Count++;
                }

                consecutiveCount = Math.Max(1, _consecutiveSearch429Count);
                backoffSeconds = ComputeSearchBackoffSeconds(retryAfterHeader, consecutiveCount, nowUtc);
                DateTime candidateUntilUtc = nowUtc.AddSeconds(backoffSeconds);

                // Never shorten an active longer backoff window.
                untilUtc = candidateUntilUtc > SearchBackoffUntil ? candidateUntilUtc : SearchBackoffUntil;
                SearchBackoffUntil = untilUtc;

                int baseLimit;
                lock (SearchConcurrencySync)
                {
                    baseLimit = CurrentSearchLimit > 0 ? CurrentSearchLimit : MaxParallelSearches;
                }

                newLimit = Math.Max(1, baseLimit / 2);
                if (SearchBackoffLimit == 0 || newLimit < SearchBackoffLimit)
                {
                    SearchBackoffLimit = newLimit;
                }
                else
                {
                    newLimit = SearchBackoffLimit;
                }
            }

            httpRateLimiter?.PauseUntil(untilUtc);

            string localUntil = untilUtc.ToLocalTime().ToString("HH:mm:ss");
            int effectiveSeconds = Math.Max(1, (int)Math.Ceiling((untilUtc - nowUtc).TotalSeconds));
            Logger.Warn($"[HowLongToBeat][ApiSearch] HTTP 429 for '{SafeStr(name)}' consecutive={consecutiveCount} retryAfter='{SafeStr(retryAfterHeader)}' pause={effectiveSeconds}s limit={newLimit} untilLocal={localUntil} untilUtc={untilUtc:HH:mm:ss}Z");

            return newLimit;
        }

        /// <summary>
        /// Resets consecutive HTTP 429 tracking after a successful search response received outside an active pause window.
        /// </summary>
        private void ResetSearchBackoffOnSuccess()
        {
            lock (BackoffSync)
            {
                if (_consecutiveSearch429Count > 0 && DateTime.UtcNow >= SearchBackoffUntil)
                {
                    _consecutiveSearch429Count = 0;
                    Common.LogDebug("[HowLongToBeat][ApiSearch] HTTP 2xx received; consecutive 429 counter reset");
                }
            }
        }

        /// <summary>
        /// Waits asynchronously until any active global HTTP 429 backoff window has expired.
        /// Respects <paramref name="cancellationToken"/> for immediate cancellation during bulk downloads.
        /// </summary>
        private async Task WaitForSearchBackoffAsync(string name, CancellationToken cancellationToken)
        {
            bool loggedWait = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                DateTime untilUtc;
                TimeSpan remaining;
                lock (BackoffSync)
                {
                    untilUtc = SearchBackoffUntil;
                    remaining = untilUtc - DateTime.UtcNow;
                }

                if (remaining <= TimeSpan.Zero)
                {
                    if (loggedWait)
                    {
                        Common.LogDebug($"[HowLongToBeat][ApiSearch] Backoff wait completed for '{SafeStr(name)}'");
                    }
                    return;
                }

                if (!loggedWait)
                {
                    loggedWait = true;
                    Logger.Info($"[HowLongToBeat][ApiSearch] Pausing {(int)Math.Ceiling(remaining.TotalSeconds)}s for HTTP 429 backoff before searching '{SafeStr(name)}' (untilLocal={untilUtc.ToLocalTime():HH:mm:ss})");
                }

                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Performs an API search for games.
        /// </summary>
        /// <param name="name">Game name to search for.</param>
        /// <param name="platform">Optional platform filter.</param>
        /// <returns>Returns a <see cref="SearchResult"/> object.</returns>
        private async Task<SearchResult> ApiSearch(string name, string platform = "", CancellationToken cancellationToken = default(CancellationToken))
        {
            ApiSearchOutcome outcome = await ApiSearchCoreAsync(name, platform, cancellationToken).ConfigureAwait(false);
            return outcome?.Result;
        }

        /// <summary>
        /// Executes an API search with global HTTP 429 pause, bounded retry, and strict cache exclusion on failures.
        /// </summary>
        /// <param name="name">Game name to search for.</param>
        /// <param name="platform">Optional platform filter.</param>
        /// <param name="cancellationToken">Caller cancellation token.</param>
        /// <returns>Structured outcome indicating success, empty results, rate limit, challenge, error, or cancellation.</returns>
        private async Task<ApiSearchOutcome> ApiSearchCoreAsync(string name, string platform = "", CancellationToken cancellationToken = default(CancellationToken))
        {
            try { EnsureMonitoringStarted(); } catch { }
            int GetSearchTarget()
            {
                try
                {
                    int baseTarget = MaxParallelSearches;
                    lock (BackoffSync)
                    {
                        if (SearchBackoffLimit > 0 && DateTime.UtcNow < SearchBackoffUntil)
                        {
                            return Math.Min(baseTarget, SearchBackoffLimit);
                        }
                    }
                    return baseTarget;
                }
                catch
                {
                    return SearchConcurrencyController?.TargetConcurrency ?? MaxParallelSearches;
                }
            }

            try
            {
                string cacheKey = (name ?? string.Empty) + "|" + (platform ?? string.Empty);
                if (SearchCache.TryGetValue(cacheKey, out SearchResult cachedResult))
                {
                    try { Common.LogDebug($"ApiSearch cache hit for '{name}' platform='" + platform + "'"); } catch { }
                    bool hasItems = cachedResult?.Data != null && cachedResult.Data.Count > 0;
                    return new ApiSearchOutcome
                    {
                        Result = cachedResult,
                        Status = hasItems ? ApiSearchOutcomeStatus.Success : ApiSearchOutcomeStatus.Empty,
                        HttpStatusCode = 200
                    };
                }

                await WaitForSearchBackoffAsync(name, cancellationToken).ConfigureAwait(false);

                bool tokenReused = !string.IsNullOrEmpty(CachedAuthToken) && DateTime.UtcNow < CachedAuthTokenExpiry;
                Tuple<Dictionary<string, string>, string> authResolution = await ResolveSearchAuthHeadersAsync(name).ConfigureAwait(false);
                if (authResolution == null)
                {
                    if (IsSearchBackoffActive())
                    {
                        try { Logger.Warn($"ApiSearch: auth unavailable during HTTP 429 backoff for '{name}'; treating search as rate-limited"); } catch { }
                        return new ApiSearchOutcome
                        {
                            Result = null,
                            Status = ApiSearchOutcomeStatus.RateLimited,
                            HttpStatusCode = 429
                        };
                    }

                    try { Logger.Warn($"ApiSearch: auth unavailable for '{name}'; search aborted"); } catch { }
                    return new ApiSearchOutcome
                    {
                        Result = null,
                        Status = ApiSearchOutcomeStatus.Error,
                        HttpStatusCode = 0
                    };
                }

                Dictionary<string, string> headerParts = authResolution.Item1;
                string searchUrl = authResolution.Item2;
                Common.LogDebug($"ApiSearch: POST endpoint='{searchUrl}' game='{name}' platform='{platform}'");

                List<HttpHeader> httpHeaders = new List<HttpHeader>
                {
                    new HttpHeader { Key = "User-Agent", Value = Web.UserAgent },
                    new HttpHeader { Key = "Origin", Value = UrlBase },
                    new HttpHeader { Key = "Referer", Value = UrlBase }
                };

                SearchParam searchParam = new SearchParam
                {
                    SearchTerms = name.Split(' ').ToList(),
                    SearchOptions = new SearchOptions { Games = new Games { Platform = platform } }
                };

                string baseJson = Serialization.ToJson(searchParam);
                var dict = Serialization.FromJson<Dictionary<string, object>>(baseJson);
                string token = headerParts.TryGetValue("Token", out string tokenValue) ? tokenValue : null;
                string hpKey = headerParts.TryGetValue("Hpkey", out string hpKeyValue) ? hpKeyValue : null;
                string hpVal = headerParts.TryGetValue("Hpval", out string hpValValue) ? hpValValue : null;
                if (!token.IsNullOrEmpty())
                {
                    httpHeaders.Add(new HttpHeader { Key = "x-auth-token", Value = token });
                }

                if (!hpKey.IsNullOrEmpty() && !hpVal.IsNullOrEmpty())
                {
                    httpHeaders.Add(new HttpHeader { Key = "x-hp-key", Value = hpKey });
                    httpHeaders.Add(new HttpHeader { Key = "x-hp-val", Value = hpVal });
                    dict[hpKey] = hpVal;
                }

                string serializedBody = Serialization.ToJson(dict);

                for (int attempt = 0; attempt <= MaxSearch429Retries; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // Pause globally before taking a semaphore slot or starting the per-request HTTP timeout.
                    await WaitForSearchBackoffAsync(name, cancellationToken).ConfigureAwait(false);

                    bool acquired = false;
                    int postLockPendingConsume = 0;
                    try
                    {
                        try
                        {
                            try
                            {
                                int target = GetSearchTarget();
                                await AdjustSemaphoreLimit(SearchSemaphore, () => CurrentSearchLimit, l => CurrentSearchLimit = l, target, SearchConcurrencySync, "ApiSearch+Initial", cancellationToken).ConfigureAwait(false);
                            }
                            catch { }

                            try
                            {
                                int targetLog = GetSearchTarget();
                                int availableLog = SearchSemaphore?.CurrentCount ?? 0;
                                int inFlightLog = Math.Max(0, targetLog - availableLog);
                                Common.LogDebug($"ApiSearch: waiting search semaphore for '{name}' target={targetLog} currentLimit={CurrentSearchLimit} available={availableLog} inFlight={inFlightLog} attempt={attempt + 1}");
                            }
                            catch { }

                            bool waitOk = true;
                            if (SearchSemaphore != null)
                            {
                                waitOk = await SearchSemaphore.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                            }
                            if (!waitOk)
                            {
                                Logger.Warn($"ApiSearch: timeout waiting search semaphore for '{name}'");
                                return new ApiSearchOutcome
                                {
                                    Result = null,
                                    Status = ApiSearchOutcomeStatus.Error,
                                    HttpStatusCode = 0
                                };
                            }
                            acquired = true;
                            try
                            {
                                int targetLog = GetSearchTarget();
                                int availableLog = SearchSemaphore?.CurrentCount ?? 0;
                                int inFlightLog = Math.Max(0, targetLog - availableLog);
                                Common.LogDebug($"ApiSearch: acquired search semaphore for '{name}' target={targetLog} currentLimit={CurrentSearchLimit} available={availableLog} inFlight={inFlightLog} attempt={attempt + 1}");
                            }
                            catch { }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Common.LogError(ex, false, false, PluginDatabase.PluginName);
                        }

                        // Wait for the global HTTP token bucket before starting the 30s per-request HTTP timeout.
                        await WaitForHttpRateLimitAsync("POST shared json", UrlBase + searchUrl, cancellationToken).ConfigureAwait(false);

                        var sw = Stopwatch.StartNew();
                        (string body, int status, string retry) postResult;
                        try
                        {
                            using (var postCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                            {
                                postCts.CancelAfter(TimeSpan.FromSeconds(30));
                                postResult = await PostJsonWithSharedClientWithStatus(UrlBase + searchUrl, serializedBody, httpHeaders, postCts.Token, skipRateLimitWait: true).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            Logger.Warn($"[HowLongToBeat][ApiSearch] HTTP POST timed out after 30s for '{SafeStr(name)}' attempt={attempt + 1}");
                            return new ApiSearchOutcome
                            {
                                Result = null,
                                Status = ApiSearchOutcomeStatus.Error,
                                HttpStatusCode = 0
                            };
                        }
                        sw.Stop();
                        string json = postResult.body ?? string.Empty;
                        int statusCode = postResult.status;
                        string retryAfterHeader = postResult.retry;
                        bool isChallengeUnresolved = false;

                        if (statusCode == 429 || LooksLikeSearchRateLimit(json, statusCode))
                        {
                            if (statusCode != 429)
                            {
                                try { Logger.Warn($"ApiSearch: HTTP body rate-limited for '{name}' status={statusCode} preview='{SafeStr(json)}'"); } catch { }
                                statusCode = 429;
                            }

                            int backoffLimit = RegisterSearch429Backoff(name, retryAfterHeader);
                            lock (SearchConcurrencySync)
                            {
                                int diff = backoffLimit - CurrentSearchLimit;
                                if (diff < 0)
                                {
                                    postLockPendingConsume = -diff;
                                }
                            }
                        }
                        else if (LooksLikeClientChallenge(json) || (statusCode == 200 && !string.IsNullOrEmpty(json) && !LooksLikeJson(json)))
                        {
                            try { Logger.Warn($"ApiSearch: Client Challenge or non-JSON body for '{name}' status={statusCode}; retrying POST via WebView"); } catch { }
                            Common.LogDebug($"ApiSearch: challenge preview='{SafeStr(json)}'");
                            ClearCachedAuthToken("ApiSearch Client Challenge");

                            (string webViewBody, int webViewStatus) = await PostSearchViaWebViewAsync(searchUrl, serializedBody).ConfigureAwait(false);
                            if (LooksLikeSearchRateLimit(webViewBody, webViewStatus))
                            {
                                json = webViewBody ?? string.Empty;
                                statusCode = 429;
                                retryAfterHeader = null;
                                int backoffLimit = RegisterSearch429Backoff(name, retryAfterHeader);
                                lock (SearchConcurrencySync)
                                {
                                    int diff = backoffLimit - CurrentSearchLimit;
                                    if (diff < 0)
                                    {
                                        postLockPendingConsume = -diff;
                                    }
                                }

                                try { Logger.Warn($"ApiSearch: WebView POST rate-limited for '{name}' status={webViewStatus} preview='{SafeStr(webViewBody)}'"); } catch { }
                            }
                            else if (webViewStatus >= 200 && webViewStatus < 300
                                && LooksLikeJson(webViewBody)
                                && !LooksLikeClientChallenge(webViewBody)
                                && webViewBody.IndexOf("\"data\"", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                json = webViewBody;
                                statusCode = webViewStatus;
                                try { Logger.Info($"ApiSearch: WebView POST ok for '{name}' status={statusCode}"); } catch { }
                            }
                            else
                            {
                                isChallengeUnresolved = true;
                                try { Logger.Warn($"ApiSearch: still blocked by Client Challenge for '{name}' after WebView POST status={webViewStatus}"); } catch { }
                                NotifyClientChallengeOnce();
                                return new ApiSearchOutcome
                                {
                                    Result = null,
                                    Status = ApiSearchOutcomeStatus.ClientChallenge,
                                    HttpStatusCode = webViewStatus > 0 ? webViewStatus : statusCode
                                };
                            }
                        }

                        try
                        {
                            try
                            {
                                RecentSearchSamples.Enqueue(sw.ElapsedMilliseconds);
                                while (RecentSearchSamples.Count > RecentSamplesWindow)
                                {
                                    RecentSearchSamples.TryDequeue(out _);
                                }
                            }
                            catch { }

                            try
                            {
                                RecentSearchStatusCodes.Enqueue(statusCode);
                                while (RecentSearchStatusCodes.Count > RecentStatusWindow)
                                {
                                    RecentSearchStatusCodes.TryDequeue(out _);
                                }
                            }
                            catch { }

                            Common.LogDebug($"ApiSearch elapsed={sw.ElapsedMilliseconds}ms tokenReused={tokenReused} status={statusCode} attempt={attempt + 1}");
                        }
                        catch { }

                        SearchResult searchResult = null;
                        bool parsedOk = false;
                        if (statusCode >= 200 && statusCode < 300)
                        {
                            ResetSearchBackoffOnSuccess();
                            parsedOk = Serialization.TryFromJson(json, out searchResult);
                        }

                        try
                        {
                            bool successSample = parsedOk && searchResult != null && searchResult.Data != null && statusCode != 429;
                            SearchConcurrencyController?.ReportSample(sw.ElapsedMilliseconds, successSample);
                        }
                        catch { }

                        if (statusCode == 429)
                        {
                            if (attempt < MaxSearch429Retries && !cancellationToken.IsCancellationRequested)
                            {
                                Logger.Warn($"[HowLongToBeat][ApiSearch] Retrying '{SafeStr(name)}' after HTTP 429 backoff (retry {attempt + 1}/{MaxSearch429Retries})");
                                continue;
                            }

                            Logger.Warn($"[HowLongToBeat][ApiSearch] Exhausted {MaxSearch429Retries} HTTP 429 retries for '{SafeStr(name)}'; result will not be cached");
                            return new ApiSearchOutcome
                            {
                                Result = null,
                                Status = ApiSearchOutcomeStatus.RateLimited,
                                HttpStatusCode = 429
                            };
                        }

                        if (ShouldCacheSearchResult(statusCode, isChallengeUnresolved, searchResult))
                        {
                            try
                            {
                                SearchCache.TryAdd(cacheKey, searchResult);
                            }
                            catch { }

                            bool hasItems = searchResult.Data != null && searchResult.Data.Count > 0;
                            return new ApiSearchOutcome
                            {
                                Result = searchResult,
                                Status = hasItems ? ApiSearchOutcomeStatus.Success : ApiSearchOutcomeStatus.Empty,
                                HttpStatusCode = statusCode
                            };
                        }

                        Common.LogDebug($"[HowLongToBeat][ApiSearch] Not caching non-success/empty response for '{SafeStr(name)}' status={statusCode} challenge={isChallengeUnresolved}");
                        return new ApiSearchOutcome
                        {
                            Result = null,
                            Status = ApiSearchOutcomeStatus.Error,
                            HttpStatusCode = statusCode
                        };
                    }
                    finally
                    {
                        if (acquired)
                        {
                            try
                            {
                                SearchSemaphore.Release();
                                Common.LogDebug($"ApiSearch: released search semaphore for '{name}'");
                            }
                            catch { }
                        }

                        if (postLockPendingConsume > 0)
                        {
                            try
                            {
                                int backoffSnapshot;
                                lock (BackoffSync)
                                {
                                    backoffSnapshot = SearchBackoffLimit;
                                }

                                if (backoffSnapshot > 0)
                                {
                                    await AdjustSemaphoreLimit(SearchSemaphore, () => CurrentSearchLimit, l => CurrentSearchLimit = l, backoffSnapshot, SearchConcurrencySync, "ApiSearch+PostBackoff", cancellationToken).ConfigureAwait(false);
                                }
                            }
                            catch { }
                        }
                    }
                }

                return new ApiSearchOutcome
                {
                    Result = null,
                    Status = ApiSearchOutcomeStatus.RateLimited,
                    HttpStatusCode = 429
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Common.LogDebug($"[HowLongToBeat][ApiSearch] Canceled while searching '{SafeStr(name)}'");
                return new ApiSearchOutcome
                {
                    Result = null,
                    Status = ApiSearchOutcomeStatus.Canceled,
                    HttpStatusCode = 0
                };
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return new ApiSearchOutcome
                {
                    Result = null,
                    Status = ApiSearchOutcomeStatus.Error,
                    HttpStatusCode = 0
                };
            }
        }

        /// <summary>
        /// Opens a selection window for the user to choose the correct game data.
        /// </summary>
        /// <param name="game">The Playnite game object.</param>
        /// <param name="data">Optional list of search results.</param>
        /// <returns>Returns a <see cref="GameHowLongToBeat"/> object if a selection is made, otherwise null.</returns>
        public GameHowLongToBeat SearchData(Game game, List<HltbDataUser> data = null)
        {
            string openMode = data == null ? "SearchDialog-AutoSearch" : string.Format("SearchDialog-PreloadedResults({0})", data.Count);
            Logger.Info(string.Format("HLTB SearchData OPEN: playniteGame='{0}' mode={1}", game?.Name ?? string.Empty, openMode));
            Common.LogDebug(string.Format("HLTB SearchData OPEN: gameId={0} mode={1}", game?.Id, openMode));

            if (API.Instance.ApplicationInfo.Mode == ApplicationMode.Desktop)
            {
                HowLongToBeatSelect ViewExtension = null;
                _ = Application.Current.Dispatcher.BeginInvoke((Action)delegate
                {
                    WindowOptions windowOptions = new WindowOptions
                    {
                        ShowMinimizeButton = false,
                        ShowMaximizeButton = false,
                        ShowCloseButton = true,
                        CanBeResizable = false,
                        Height = 600,
                        Width = 700
                    };

                    ViewExtension = new HowLongToBeatSelect(game, data);
                    Window windowExtension = PlayniteUiHelper.CreateExtensionWindow(ResourceProvider.GetString("LOCSelection") + " - " + game.Name + " - " + (game.Source?.Name ?? "Playnite"), ViewExtension, windowOptions);
                    _ = windowExtension.ShowDialog();
                }).Wait();

                if (ViewExtension?.GameHowLongToBeat?.Items.Count > 0)
                {
                    var picked = ViewExtension.GameHowLongToBeat.Items.FirstOrDefault();
                    Logger.Info(string.Format(
                        "HLTB SearchData RESULT: playniteGame='{0}' hltbId='{1}' title='{2}' url='{3}' urlImg='{4}' main={5}s",
                        game?.Name ?? string.Empty,
                        picked?.Id ?? string.Empty,
                        picked?.Name ?? string.Empty,
                        picked?.Url ?? string.Empty,
                        picked?.UrlImg ?? string.Empty,
                        picked?.GameHltbData?.MainStoryClassic ?? 0));
                    return ViewExtension.GameHowLongToBeat;
                }

                Logger.Info(string.Format("HLTB SearchData RESULT: playniteGame='{0}' cancelled or empty", game?.Name ?? string.Empty));
            }

            return null;
        }

        /// <summary>
        /// Searches automatically for the best matching HowLongToBeat entry for a game.
        /// </summary>
        public HltbDataUser SearchDataAuto(string gameName, string platform = "")
        {
            return SearchDataAuto(gameName, platform, CancellationToken.None, out _, out _, out _);
        }

        /// <summary>
        /// Searches automatically for the best matching HowLongToBeat entry while reporting HTTP 429 rate limits, Client Challenges, and timeouts.
        /// </summary>
        internal HltbDataUser SearchDataAuto(string gameName, string platform, CancellationToken cancellationToken, out bool rateLimited, out bool clientChallenge, out bool timedOut)
        {
            rateLimited = false;
            clientChallenge = false;
            timedOut = false;
            string traceId = null;
            try
            {
                if (string.IsNullOrEmpty(gameName))
                {
                    return null;
                }

                // Apply manual aliases (exact normalized match) early so all subsequent matching uses the aliased title.
                try
                {
                    var settings = PluginDatabase?.PluginSettings;
                    var userDataPath = PluginDatabase?.Plugin?.GetPluginUserDataPath();
                    var aliased = GameNameAliases.ApplyAlias(gameName, settings, userDataPath);
                    if (!string.IsNullOrEmpty(aliased) && !aliased.IsEqual(gameName))
                    {
                        Common.LogDebug($"HLTB aliases: '{SafeStr(gameName)}' -> '{SafeStr(aliased)}'");
                        gameName = aliased;
                    }
                }
                catch { }

                traceId = Guid.NewGuid().ToString("N").Substring(0, 8);

                var hltbSettings = PluginDatabase?.PluginSettings;

                if (Common.IsVerboseLoggingEffective)
                {
                    try
                    {
                        Common.LogDebug($"SearchDataAuto[{traceId}]: start name='{SafeStr(gameName)}' platform='{SafeStr(platform)}' UseMatchValue={hltbSettings?.UseMatchValue} MatchValue={hltbSettings?.MatchValue}");
                    }
                    catch { }
                }

                List<HltbSearch> results = null;
                HltbSearchBatchResult batchResult = null;
                bool gotResults = false;
                int searchTimeoutMs = 15000 + MaxSearch429WaitBudgetMs;
                try
                {
                    // First pass: fast search (no details fetch). Budget covers bounded HTTP 429 backoff waits; per-request HTTP timeout remains 30s.
                    gotResults = TaskHelpers.TryRunSyncWithTimeout(
                        ct => SearchTwoMethodWithStatusAsync(gameName, platform, false, ct),
                        out batchResult,
                        searchTimeoutMs,
                        cancellationToken,
                        Logger);

                    if (batchResult != null)
                    {
                        rateLimited = batchResult.RateLimited;
                        clientChallenge = batchResult.ClientChallenge;
                        results = batchResult.Results;
                    }
                }
                catch (Exception ex)
                {
                    if (Common.IsVerboseLoggingEffective)
                    {
                        try { Logger.Warn(ex, $"SearchDataAuto[{traceId}]: SearchTwoMethod threw for name='{SafeStr(gameName)}' platform='{SafeStr(platform)}'"); } catch { }
                    }
                    results = null;
                }

                if (clientChallenge || rateLimited)
                {
                    Common.LogDebug($"SearchDataAuto[{traceId}]: aborted due to rateLimited={rateLimited} clientChallenge={clientChallenge} for '{SafeStr(gameName)}'");
                    return null;
                }

                if (!gotResults)
                {
                    timedOut = !cancellationToken.IsCancellationRequested;
                    if (timedOut)
                    {
                        Logger.Warn($"SearchDataAuto[{traceId}]: SearchTwoMethod timed out after {searchTimeoutMs}ms for '{SafeStr(gameName)}'");
                    }
                    else if (Common.IsVerboseLoggingEffective)
                    {
                        try { Common.LogDebug($"SearchDataAuto[{traceId}]: no results (canceled)"); } catch { }
                    }
                    return null;
                }

                if (results == null || results.Count == 0)
                {
                    if (Common.IsVerboseLoggingEffective)
                    {
                        try { Common.LogDebug($"SearchDataAuto[{traceId}]: no results"); } catch { }
                    }
                    return null;
                }

                if (Common.IsVerboseLoggingEffective)
                {
                    try
                    {
                        Common.LogDebug($"SearchDataAuto[{traceId}]: results count={results.Count}");
                        int take = Math.Min(8, results.Count);
                        for (int i = 0; i < take; i++)
                        {
                            var r = results[i];
                            var d = r?.Data;
                            long ttb = 0;
                            bool hasAnyTime = false;
                            try
                            {
                                ttb = d?.GameHltbData?.TimeToBeat ?? 0;
                                hasAnyTime = ttb > 0 || (d?.GameHltbData?.MainStoryClassic ?? 0) > 0 || (d?.GameHltbData?.SoloClassic ?? 0) > 0;
                            }
                            catch { }

                            Common.LogDebug($"SearchDataAuto[{traceId}]: candidate[{i}] score={r?.MatchPercent} id={SafeStr(d?.Id)} title='{SafeStr(d?.Name)}' platform='{SafeStr(d?.Platform)}' hasTime={hasAnyTime} ttb={ttb} needsDetails={d?.NeedsDetails}");
                        }
                    }
                    catch { }
                }

                try
                {
                    var nQuery = PlayniteTools.NormalizeGameName(gameName ?? string.Empty, true, true);
                    if (!string.IsNullOrEmpty(nQuery))
                    {
                        var exact = results
                            .Where(r => r?.Data != null)
                            .Select(r => new { r.MatchPercent, Data = r.Data, Norm = PlayniteTools.NormalizeGameName(r.Data?.Name ?? string.Empty, true, true) })
                            .Where(x => !string.IsNullOrEmpty(x.Norm) && x.Norm.IsEqual(nQuery))
                            .OrderByDescending(x => x.MatchPercent)
                            .FirstOrDefault();

                        if (exact?.Data != null)
                        {
                            if (hltbSettings != null && hltbSettings.UseMatchValue && exact.MatchPercent < hltbSettings.MatchValue && exact.MatchPercent < 98)
                            {
                                if (Common.IsVerboseLoggingEffective)
                                {
                                    try { Common.LogDebug($"SearchDataAuto[{traceId}]: exact normalized match rejected by MatchValue score={exact.MatchPercent} threshold={hltbSettings.MatchValue}"); } catch { }
                                }
                                return null;
                            }

                            if (Common.IsVerboseLoggingEffective)
                            {
                                try { Common.LogDebug($"SearchDataAuto[{traceId}]: selected exact normalized match id={SafeStr(exact.Data?.Id)} title='{SafeStr(exact.Data?.Name)}' score={exact.MatchPercent}"); } catch { }
                            }

                            return exact.Data;
                        }
                    }
                }
                catch { }

                var best = results[0];
                if (best?.Data == null)
                {
                    if (Common.IsVerboseLoggingEffective)
                    {
                        try { Common.LogDebug($"SearchDataAuto[{traceId}]: best result had null data"); } catch { }
                    }
                    return null;
                }

                try
                {
                    if (hltbSettings != null && hltbSettings.UseMatchValue && best.MatchPercent < hltbSettings.MatchValue)
                    {
                        if (best.MatchPercent >= 98)
                        {
                            if (Common.IsVerboseLoggingEffective)
                            {
                                try { Common.LogDebug($"SearchDataAuto[{traceId}]: best below MatchValue but accepted via near-perfect safety net score={best.MatchPercent} threshold={hltbSettings.MatchValue}"); } catch { }
                            }
                            return best.Data;
                        }

                        if (Common.IsVerboseLoggingEffective)
                        {
                            try { Common.LogDebug($"SearchDataAuto[{traceId}]: rejected by MatchValue bestScore={best.MatchPercent} threshold={hltbSettings.MatchValue}"); } catch { }
                        }
                        return null;
                    }
                }
                catch { }

                // 2) Ambiguity handling: if multiple top results are close in score,
                // fetch details for top candidates and prefer one that actually has times.
                try
                {
                    if (results.Count > 1)
                    {
                        var second = results[1];
                        bool ambiguous = false;
                        try
                        {
                            ambiguous = (best.MatchPercent < 100 && second != null && (best.MatchPercent - second.MatchPercent) <= 3);
                        }
                        catch { }

                        if (Common.IsVerboseLoggingEffective)
                        {
                            try { Common.LogDebug($"SearchDataAuto[{traceId}]: ambiguity check best={best.MatchPercent} second={second?.MatchPercent} ambiguous={ambiguous}"); } catch { }
                        }

                        if (ambiguous)
                        {
                            List<HltbSearch> enriched = null;
                            try
                            {
                                enriched = TaskHelpers.RunSyncWithTimeout(() => SearchTwoMethod(gameName, platform, includeExtendedTimes: true), 20000);
                            }
                            catch (Exception ex)
                            {
                                if (Common.IsVerboseLoggingEffective)
                                {
                                    try { Logger.Warn(ex, $"SearchDataAuto[{traceId}]: enrichment SearchTwoMethod threw for name='{SafeStr(gameName)}' platform='{SafeStr(platform)}'"); } catch { }
                                }
                                enriched = null;
                            }

                            if (enriched != null && enriched.Count > 0)
                            {
                                if (Common.IsVerboseLoggingEffective)
                                {
                                    try
                                    {
                                        Common.LogDebug($"SearchDataAuto[{traceId}]: enriched count={enriched.Count}");
                                        int take = Math.Min(8, enriched.Count);
                                        for (int i = 0; i < take; i++)
                                        {
                                            var r = enriched[i];
                                            var d = r?.Data;
                                            long ttb = 0;
                                            bool hasAnyTime = false;
                                            try
                                            {
                                                ttb = d?.GameHltbData?.TimeToBeat ?? 0;
                                                hasAnyTime = ttb > 0 || (d?.GameHltbData?.MainStoryClassic ?? 0) > 0 || (d?.GameHltbData?.SoloClassic ?? 0) > 0;
                                            }
                                            catch { }

                                            Common.LogDebug($"SearchDataAuto[{traceId}]: enriched[{i}] score={r?.MatchPercent} id={SafeStr(d?.Id)} title='{SafeStr(d?.Name)}' platform='{SafeStr(d?.Platform)}' hasTime={hasAnyTime} ttb={ttb} needsDetails={d?.NeedsDetails}");
                                        }
                                    }
                                    catch { }
                                }

                                var withTimes = enriched
                                    .Where(r => r?.Data?.GameHltbData != null)
                                    .Where(r =>
                                    {
                                        try
                                        {
                                            return r.Data.GameHltbData.TimeToBeat > 0 || r.Data.GameHltbData.MainStoryClassic > 0 || r.Data.GameHltbData.MainExtraClassic > 0 || r.Data.GameHltbData.CompletionistClassic > 0 || r.Data.GameHltbData.SoloClassic > 0;
                                        }
                                        catch { return false; }
                                    })
                                    .OrderByDescending(r => r.MatchPercent)
                                    .FirstOrDefault();

                                if (withTimes?.Data != null)
                                {
                                    if (hltbSettings != null && hltbSettings.UseMatchValue && withTimes.MatchPercent < hltbSettings.MatchValue && withTimes.MatchPercent < 98)
                                    {
                                        if (Common.IsVerboseLoggingEffective)
                                        {
                                            try { Common.LogDebug($"SearchDataAuto[{traceId}]: enriched withTimes rejected by MatchValue score={withTimes.MatchPercent} threshold={hltbSettings.MatchValue}"); } catch { }
                                        }
                                        return null;
                                    }

                                    if (Common.IsVerboseLoggingEffective)
                                    {
                                        try { Common.LogDebug($"SearchDataAuto[{traceId}]: selected enriched withTimes id={SafeStr(withTimes.Data?.Id)} title='{SafeStr(withTimes.Data?.Name)}' score={withTimes.MatchPercent}"); } catch { }
                                    }
                                    return withTimes.Data;
                                }

                                var bestEnriched = enriched[0];
                                if (bestEnriched?.Data != null)
                                {
                                    if (hltbSettings != null && hltbSettings.UseMatchValue && bestEnriched.MatchPercent < hltbSettings.MatchValue && bestEnriched.MatchPercent < 98)
                                    {
                                        if (Common.IsVerboseLoggingEffective)
                                        {
                                            try { Common.LogDebug($"SearchDataAuto[{traceId}]: bestEnriched rejected by MatchValue score={bestEnriched.MatchPercent} threshold={hltbSettings.MatchValue}"); } catch { }
                                        }
                                        return null;
                                    }

                                    if (Common.IsVerboseLoggingEffective)
                                    {
                                        try { Common.LogDebug($"SearchDataAuto[{traceId}]: selected bestEnriched id={SafeStr(bestEnriched.Data?.Id)} title='{SafeStr(bestEnriched.Data?.Name)}' score={bestEnriched.MatchPercent}"); } catch { }
                                    }
                                    return bestEnriched.Data;
                                }
                            }

                            if (best.MatchPercent >= 98)
                            {
                                if (Common.IsVerboseLoggingEffective)
                                {
                                    try { Common.LogDebug($"SearchDataAuto[{traceId}]: ambiguous but fell back to near-perfect best score={best.MatchPercent} id={SafeStr(best.Data?.Id)}"); } catch { }
                                }
                                return best.Data;
                            }
                        }
                    }
                }
                catch { }

                if (Common.IsVerboseLoggingEffective)
                {
                    try { Common.LogDebug($"SearchDataAuto[{traceId}]: selected best (default) id={SafeStr(best.Data?.Id)} title='{SafeStr(best.Data?.Name)}' score={best.MatchPercent}"); } catch { }
                }

                return best.Data;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase?.PluginName); } catch { }
                return null;
            }
        }

        #endregion

        #region user account

        /// <summary>
        /// Checks if the user is currently logged in to HowLongToBeat (async).
        /// </summary>
        /// <returns>True if logged in, otherwise false.</returns>
        public async Task<bool> GetIsUserLoggedInAsync()
        {
            // Avoid getting stuck in a "logged out" state if this method is called before PluginDatabase is loaded.
            // Use stored cookies directly to check the current session.
            try
            {
                var now = DateTime.UtcNow;
                if (lastLoginCheckResult != null)
                {
                    var ttl = lastLoginCheckResult == true ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1);
                    if (now - lastLoginCheckUtc < ttl)
                    {
                        return lastLoginCheckResult.Value;
                    }
                }

                int userId = await GetUserId().ConfigureAwait(false);
                UserId = userId;
                IsConnected = userId != 0;

                lastLoginCheckUtc = now;
                lastLoginCheckResult = userId != 0;

                Logger.Info($"HLTB Auth: session check userId={userId} loggedIn={userId != 0}");
                Common.LogDebug($"HLTB Auth: GetIsUserLoggedInAsync userId={userId} IsConnected={IsConnected} cached={(lastLoginCheckResult != null)}");

                return userId != 0;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
                UserId = 0;
                IsConnected = false;
                lastLoginCheckUtc = DateTime.UtcNow;
                lastLoginCheckResult = false;
                return false;
            }
        }

        public bool GetIsUserLoggedIn()
        {
            try
            {
                return Task.Run(() => GetIsUserLoggedInAsync()).Result;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, false, PluginDatabase?.PluginName); } catch { }
                return false;
            }
        }

        /// <summary>
        /// Initiates the login process for HowLongToBeat.
        /// </summary>
        public void Login()
        {
            try
            {
                if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
                {
                    Application.Current.Dispatcher.Invoke((Action)RunLoginWebViewDialog);
                }
                else
                {
                    RunLoginWebViewDialog();
                }
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
            }
        }

        /// <summary>
        /// Opens the login WebView dialog, captures cookies after it closes, then refreshes user data.
        /// Cookie extraction must run after <see cref="IWebView.OpenDialog"/> returns; reading cookies while the dialog is open can block indefinitely.
        /// </summary>
        private void RunLoginWebViewDialog()
        {
            Logger.Info("HLTB Auth: opening login WebView");

            bool loginRedirectDetected = false;
            IWebView webView = null;
            EventHandler<WebViewLoadingChangedEventArgs> loadingHandler = null;
            System.Windows.Threading.DispatcherTimer redirectPollTimer = null;

            try
            {
                WebViewSettings settings = new WebViewSettings
                {
                    JavaScriptEnabled = true,
                    WindowHeight = 670,
                    WindowWidth = 490,
                    UserAgent = Web.UserAgent
                };

                webView = API.Instance.WebViews.CreateView(settings);
                loadingHandler = (sender, e) =>
                {
                    if (!loginRedirectDetected)
                    {
                        loginRedirectDetected = TryCompleteLoginRedirect(webView);
                    }
                };
                webView.LoadingChanged += loadingHandler;

                redirectPollTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(500)
                };
                redirectPollTimer.Tick += (sender, e) =>
                {
                    if (!loginRedirectDetected)
                    {
                        loginRedirectDetected = TryCompleteLoginRedirect(webView);
                    }
                };
                redirectPollTimer.Start();

                IsConnected = false;
                webView.Navigate(UrlLogOut);
                webView.OpenDialog();
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
            }
            finally
            {
                if (redirectPollTimer != null)
                {
                    redirectPollTimer.Stop();
                }

                if (webView != null)
                {
                    if (loadingHandler != null)
                    {
                        webView.LoadingChanged -= loadingHandler;
                    }

                    try
                    {
                        if (loginRedirectDetected)
                        {
                            Logger.Info($"HLTB Auth: login dialog closed, user='{UserLogin}'");
                            Common.LogDebug("HLTB Auth: extracting cookies after dialog close");

                            List<HttpCookie> cookies = ExtractLoginWebViewCookies(webView);
                            bool saved = CookiesTools.SetStoredCookies(cookies);
                            Logger.Info($"HLTB Auth: captured cookies from login webview count={cookies?.Count ?? 0} saved={saved}");
                            Common.LogDebug($"HLTB Auth: login capture saved={saved}");
                            LogCookieSummary("login captured", cookies);

                            lastLoginCheckResult = null;
                            lastLoginCheckUtc = DateTime.MinValue;

                            PluginDatabase.PluginSettings.UserLogin = UserLogin;
                            PluginDatabase.Plugin.SavePluginSettings(PluginDatabase.PluginSettings);

                            FireAndForget(Task.Run(async () =>
                            {
                                try
                                {
                                    UserId = await GetUserId().ConfigureAwait(false);
                                    IsConnected = UserId != 0;
                                    Logger.Info($"HLTB Auth: post-login userId={UserId}");
                                    Common.LogDebug($"HLTB Auth: post-login IsConnected={IsConnected} UserLogin='{UserLogin}'");
                                }
                                catch (Exception ex)
                                {
                                    try { Logger.Warn(ex, "HLTB Auth: post-login GetUserId failed"); } catch { }
                                }

                                try { PluginDatabase.RefreshUserData(); }
                                catch (Exception ex)
                                {
                                    try { Logger.Warn(ex, "HLTB Auth: post-login RefreshUserData failed"); } catch { }
                                }
                            }), "post-login refresh");
                        }
                        else
                        {
                            Logger.Info("HLTB Auth: login dialog closed without authentication");
                        }
                    }
                    catch (Exception ex)
                    {
                        try { Logger.Warn(ex, "HLTB Auth: post-login cookie capture failed"); } catch { }
                        try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
                    }
                    finally
                    {
                        try { webView.Dispose(); } catch { }
                    }
                }

                try { LoginCompleted?.Invoke(this, EventArgs.Empty); } catch { }
            }
        }

        /// <summary>
        /// Detects a successful login redirect and closes the login WebView on the next dispatcher frame.
        /// </summary>
        /// <returns><c>true</c> when a login redirect was detected.</returns>
        private bool TryCompleteLoginRedirect(IWebView webView)
        {
            if (webView == null)
            {
                return false;
            }

            try
            {
                string address = webView.GetCurrentAddress();
                Common.LogDebug($"HLTB Auth Login: checking url='{address}'");

                string userLogin;
                if (!TryParseLoginUserUrl(address, out userLogin))
                {
                    return false;
                }

                UserLogin = userLogin;
                IsConnected = true;
                Logger.Info($"HLTB Auth: login redirect detected user='{userLogin}', scheduling WebView close");

                _ = Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        webView.Close();
                        Logger.Info("HLTB Auth: login WebView close requested");
                    }
                    catch (Exception ex)
                    {
                        try { Logger.Warn(ex, "HLTB Auth: webView.Close failed after login redirect"); } catch { }
                    }
                }), System.Windows.Threading.DispatcherPriority.Normal);

                return true;
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, "HLTB Auth: login redirect check failed"); } catch { }
                Common.LogDebug($"HLTB Auth Login: redirect check error url='{webView?.GetCurrentAddress() ?? string.Empty}'");
                return false;
            }
        }

        /// <summary>
        /// Reads cookies from the login WebView after the dialog has closed.
        /// </summary>
        private List<HttpCookie> ExtractLoginWebViewCookies(IWebView webView)
        {
            try
            {
                List<HttpCookie> cookies = webView.GetCookies();
                if (cookies == null || cookies.Count == 0)
                {
                    Logger.Warn("HLTB Auth: login WebView returned no cookies");
                    return new List<HttpCookie>();
                }

                if (CookiesDomains == null || CookiesDomains.Count == 0)
                {
                    return cookies;
                }

                return cookies
                    .Where(c => c != null && CookiesDomains.Any(d => d.Contains(c.Domain ?? string.Empty, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, "HLTB Auth: failed to read cookies from login WebView"); } catch { }
                return new List<HttpCookie>();
            }
        }

        /// <summary>
        /// Returns whether the address points to a HowLongToBeat user profile page and extracts the login name.
        /// </summary>
        private static bool TryParseLoginUserUrl(string address, out string userLogin)
        {
            userLogin = string.Empty;
            if (address.IsNullOrEmpty())
            {
                return false;
            }

            string[] prefixes =
            {
                "https://howlongtobeat.com/user/",
                "https://www.howlongtobeat.com/user/",
                "http://howlongtobeat.com/user/",
                "http://www.howlongtobeat.com/user/"
            };

            foreach (string prefix in prefixes)
            {
                if (!address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string loginPart = address.Substring(prefix.Length);
                loginPart = WebUtility.HtmlDecode(loginPart);

                int queryIndex = loginPart.IndexOf('?');
                if (queryIndex >= 0)
                {
                    loginPart = loginPart.Substring(0, queryIndex);
                }

                int hashIndex = loginPart.IndexOf('#');
                if (hashIndex >= 0)
                {
                    loginPart = loginPart.Substring(0, hashIndex);
                }

                userLogin = loginPart.Trim().TrimEnd('/');
                return !userLogin.IsNullOrEmpty();
            }

            return false;
        }

        /// <summary>
        /// Returns whether the API payload looks like JSON.
        /// </summary>
        private static bool LooksLikeJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.TrimStart();
            return trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal);
        }

        /// <summary>
        /// Downloads the current user payload from the HTTP API using stored cookies.
        /// </summary>
        private async Task<string> FetchUserIdHttpResponseAsync(List<HttpCookie> cookies)
        {
            List<HttpHeader> headers = new List<HttpHeader>
            {
                new HttpHeader { Key = "Accept", Value = "application/json, text/javascript, */*; q=0.01" },
                new HttpHeader { Key = "Referer", Value = UrlBase }
            };

            return await Web.DownloadStringData(UrlUser, headers, cookies).ConfigureAwait(false);
        }

        /// <summary>
        /// Parses a HowLongToBeat <c>/api/user</c> JSON response and extracts the user id.
        /// </summary>
        private bool TryParseUserIdFromApiResponse(string response, out int userId)
        {
            userId = 0;

            if (string.IsNullOrWhiteSpace(response) || response == "{}")
            {
                return true;
            }

            if (!LooksLikeJson(response))
            {
                try { Logger.Warn($"HLTB Auth: GetUserId unexpected response (not JSON): {SafeStr(response)}"); } catch { }
                Common.LogDebug($"HLTB Auth: GetUserId non-JSON response='{response}'");
                return false;
            }

            try
            {
                dynamic parsed = Serialization.FromJson<dynamic>(response);
                userId = parsed?.data[0]?.user_id ?? 0;
                Common.LogDebug($"HLTB Auth: GetUserId parsed userId={userId} responseLen={response.Length}");
                return true;
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, "HLTB Auth: failed to parse GetUserId JSON response"); } catch { }
                Common.LogDebug($"HLTB Auth: GetUserId JSON parse error preview='{SafeStr(response)}'");
                return false;
            }
        }

        /// <summary>
        /// Retrieves the user ID of the currently logged-in user.
        /// </summary>
        /// <returns>User ID as integer, or 0 if not logged in.</returns>
        private async Task<int> GetUserId()
        {
            try
            {
                List<HttpCookie> cookies = CookiesTools.GetStoredCookies();
                LogCookieSummary("GetUserId stored", cookies);

                if (cookies == null || cookies.Count == 0)
                {
                    try { Logger.Info("HLTB Auth: no stored cookies available"); } catch { }
                    return 0;
                }

                string httpResponse = await FetchUserIdHttpResponseAsync(cookies).ConfigureAwait(false);
                Common.LogDebug($"HLTB Auth: GetUserId HTTP responseLen={httpResponse?.Length ?? 0} preview='{SafeStr(httpResponse)}'");

                int userId;
                if (TryParseUserIdFromApiResponse(httpResponse, out userId))
                {
                    if (userId > 0)
                    {
                        Logger.Info($"HLTB Auth: GetUserId ok userId={userId}");
                        return userId;
                    }

                    if (string.IsNullOrWhiteSpace(httpResponse) || httpResponse == "{}")
                    {
                        Logger.Warn("HLTB Auth: GetUserId HTTP session empty; trying WebView fallback");
                        Common.LogDebug("HLTB Auth: GetUserId HTTP empty response with stored cookies");
                    }
                    else
                    {
                        Logger.Info("HLTB Auth: GetUserId: no active session");
                        return 0;
                    }
                }
                else
                {
                    Logger.Warn("HLTB Auth: GetUserId HTTP returned unexpected content; trying WebView fallback");
                }

                string webViewResponse = await Web.DownloadPageText(UrlUser, cookies).ConfigureAwait(false);
                Common.LogDebug($"HLTB Auth: GetUserId WebView responseLen={webViewResponse?.Length ?? 0} preview='{SafeStr(webViewResponse)}'");

                if (TryParseUserIdFromApiResponse(webViewResponse, out userId))
                {
                    if (userId > 0)
                    {
                        Logger.Info($"HLTB Auth: GetUserId ok via WebView fallback userId={userId}");
                    }
                    else
                    {
                        Logger.Warn("HLTB Auth: GetUserId failed after WebView fallback");
                    }

                    return userId;
                }

                Logger.Warn("HLTB Auth: GetUserId could not parse WebView response");
                return 0;
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, "HLTB Auth: GetUserId failed"); } catch { }
                Common.LogError(ex, false);
                return 0;
            }
        }

        /// <summary>
        /// Retrieves the list of games for the current user, falling back to an offscreen WebView POST on Client Challenge.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <param name="onClientChallenge">Optional callback invoked as soon as a Client Challenge is detected.</param>
        /// <returns>Tuple containing the parsed <see cref="UserGamesList"/> (or <c>null</c>) and whether failure was due to a Client Challenge.</returns>
        private async Task<(UserGamesList list, bool isClientChallenge)> GetUserGamesListWithStatusAsync(
            CancellationToken cancellationToken = default(CancellationToken),
            Action onClientChallenge = null)
        {
            try
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return (null, false);
                }

                int effectiveUserId = UserId != 0 ? UserId : (PluginDatabase?.UserHltbData?.UserId ?? 0);
                if (effectiveUserId <= 0)
                {
                    Logger.Warn("GetUserGamesList: missing userId; cannot fetch user games list");
                    return (null, false);
                }

                List<HttpCookie> cookies = CookiesTools.GetStoredCookies();
                UserGamesListParam userGamesListParam = new UserGamesListParam { UserId = effectiveUserId };
                string payload = Serialization.ToJson(userGamesListParam);
                string referer = UrlBase + "/";
                List<KeyValuePair<string, string>> headers = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("Origin", UrlBase),
                    new KeyValuePair<string, string>("Referer", referer)
                };

                string url = string.Format(UrlUserGamesList, effectiveUserId);
                Common.LogDebug($"GetUserGamesList: POST {url} userId={effectiveUserId}");

                string json;
                int statusCode;
                bool httpTimedOut = false;
                using (CancellationTokenSource httpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    httpCts.CancelAfter(UserGamesListHttpTimeoutMs);
                    (json, statusCode) = await PostJson(url, payload, cookies, headers, httpCts.Token).ConfigureAwait(false);
                    httpTimedOut = httpCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    Logger.Warn($"GetUserGamesList: canceled before completion for userId={effectiveUserId}");
                    return (null, false);
                }

                bool isChallenge = LooksLikeClientChallenge(json);
                if (isChallenge)
                {
                    onClientChallenge?.Invoke();
                }

                bool needsWebViewFallback = httpTimedOut || string.IsNullOrEmpty(json) || isChallenge || !LooksLikeJson(json);

                if (needsWebViewFallback)
                {
                    if (httpTimedOut)
                    {
                        Logger.Warn($"GetUserGamesList: HTTP POST timed out after {UserGamesListHttpTimeoutMs}ms (userId={effectiveUserId}); retrying POST via WebView");
                    }
                    else
                    {
                        Logger.Warn($"GetUserGamesList: Client Challenge or non-JSON response (status={statusCode}, responseLen={json?.Length ?? 0}); retrying POST via WebView");
                    }

                    string endpoint = $"/api/user/{effectiveUserId}/games/list";
                    (string webViewJson, int webViewStatus) = await PostJsonViaWebViewAsync(endpoint, payload, referer, "GetUserGamesList", cancellationToken).ConfigureAwait(false);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        Logger.Warn($"GetUserGamesList: canceled during WebView POST for userId={effectiveUserId}");
                        return (null, isChallenge);
                    }

                    bool webViewHttpOk = webViewStatus >= 200 && webViewStatus < 300;
                    if (webViewHttpOk
                        && !string.IsNullOrEmpty(webViewJson)
                        && !webViewJson.StartsWith("ERROR:", StringComparison.Ordinal)
                        && LooksLikeJson(webViewJson)
                        && !LooksLikeClientChallenge(webViewJson))
                    {
                        json = webViewJson;
                        Logger.Info($"GetUserGamesList: WebView POST ok userId={effectiveUserId} status={webViewStatus}");
                    }
                    else
                    {
                        bool webViewExplicitHttpFailure = webViewStatus > 0 && !webViewHttpOk && !LooksLikeClientChallenge(webViewJson);
                        bool stillChallenge = !webViewExplicitHttpFailure && (isChallenge || LooksLikeClientChallenge(webViewJson));
                        if (stillChallenge)
                        {
                            onClientChallenge?.Invoke();
                        }

                        Logger.Warn($"GetUserGamesList: WebView POST failed or still blocked (status={webViewStatus}, isChallenge={stillChallenge}, responseLen={webViewJson?.Length ?? 0})");
                        if (stillChallenge)
                        {
                            NotifyClientChallengeOnce();
                        }

                        return (null, stillChallenge);
                    }
                }
                else if (statusCode < 200 || statusCode >= 300)
                {
                    Logger.Warn($"GetUserGamesList: HTTP {statusCode} for userId={effectiveUserId}");
                    return (null, false);
                }

                bool parsed = Serialization.TryFromJson(json, out UserGamesList userGamesList, out Exception parseEx);
                if (parseEx != null)
                {
                    Common.LogError(parseEx, false, false, PluginDatabase.PluginName);
                }

                if (!parsed || userGamesList?.Data?.GamesList == null)
                {
                    Logger.Warn($"GetUserGamesList: could not parse UserGamesList JSON response (userId={effectiveUserId}, responseLen={json?.Length ?? 0})");
                    return (null, false);
                }

                Common.LogDebug($"GetUserGamesList: ok userId={effectiveUserId} count={userGamesList.Data.GamesList.Count}");
                return (userGamesList, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Logger.Warn("GetUserGamesList: canceled");
                return (null, false);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return (null, false);
            }
        }

        /// <summary>
        /// Retrieves the list of games for the current user.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <returns>Returns a <see cref="UserGamesList"/> object.</returns>
        private async Task<UserGamesList> GetUserGamesList(CancellationToken cancellationToken = default(CancellationToken))
        {
            (UserGamesList list, _) = await GetUserGamesListWithStatusAsync(cancellationToken).ConfigureAwait(false);
            return list;
        }

        /// <summary>
        /// Converts a <see cref="GamesList"/> entry to a <see cref="TitleList"/>.
        /// </summary>
        /// <param name="gamesList">The games list entry.</param>
        /// <returns>Returns a <see cref="TitleList"/> object.</returns>
        private TitleList GetTitleList(GamesList gamesList)
        {
            try
            {
                _ = DateTime.TryParse(gamesList.DateUpdated, out DateTime lastUpdate);
                _ = DateTime.TryParse(gamesList.DateComplete, out DateTime completion);
                _ = DateTime.TryParse(gamesList.DateStart, out DateTime dateStart);
                DateTime? completionFinal = null;
                if (completion != default)
                {
                    completionFinal = completion;
                }

                TitleList titleList = new TitleList
                {
                    UserGameId = gamesList.Id.ToString(),
                    GameName = gamesList.CustomTitle,
                    Platform = gamesList.Platform,
                    Id = gamesList.GameId.ToString(),
                    CurrentTime = gamesList.InvestedPro,
                    IsReplay = gamesList.PlayCount == 2,
                    IsIncludesDlc = gamesList.PlayDlc == 1,
                    IsRetired = gamesList.ListRetired == 1,
                    Storefront = gamesList.PlayStorefront,
                    StartDate = dateStart,
                    LastUpdate = lastUpdate,
                    Completion = completionFinal,
                    HltbUserData = new HltbData
                    {
                        GameType = gamesList.GameType.IsEqual("game") ? GameType.Game : gamesList.GameType.IsEqual("multi") ? GameType.Multi : GameType.Compil,
                        MainStoryClassic = gamesList.CompMain,
                        MainExtraClassic = gamesList.CompPlus,
                        CompletionistClassic = gamesList.Comp100,
                        SoloClassic = 0,
                        CoOpClassic = gamesList.InvestedCo,
                        VsClassic = gamesList.InvestedMp
                    },
                    GameStatuses = new List<GameStatus>()
                };

                if (gamesList.ListBacklog == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.Backlog });
                }

                if (gamesList.ListComp == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.Completed });
                }

                if (gamesList.ListCustom == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.CustomTab });
                }

                if (gamesList.ListPlaying == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.Playing });
                }

                if (gamesList.ListReplay == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.Replays });
                }

                if (gamesList.ListRetired == 1)
                {
                    titleList.GameStatuses.Add(new GameStatus { Status = StatusType.Retired });
                }

                return titleList;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return null;
            }
        }

        /// <summary>
        /// Retrieves the edit data for a specific user game entry, falling back to an offscreen WebView on Client Challenge.
        /// </summary>
        /// <param name="gameName">The name of the game.</param>
        /// <param name="userGameId">The user game ID.</param>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <returns>Returns an <see cref="EditData"/> object, or <c>null</c> when unavailable.</returns>
        public async Task<EditData> GetEditData(string gameName, string userGameId, CancellationToken cancellationToken = default(CancellationToken))
        {
            Logger.Info($"GetEditData({gameName}, {userGameId})");
            string editUrl = string.Format(UrlPostDataEdit, userGameId);

            using (CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                linkedCts.CancelAfter(SyncRequestTimeoutMs);

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (linkedCts.IsCancellationRequested)
                    {
                        Logger.Warn($"GetEditData({gameName}, {userGameId}): canceled or timed out before attempt={attempt + 1}");
                        return null;
                    }

                    try
                    {
                        List<HttpCookie> cookies = CookiesTools.GetStoredCookies();
                        string response = await Web.DownloadStringData(editUrl, cookies).ConfigureAwait(false);
                        if (linkedCts.IsCancellationRequested)
                        {
                            Logger.Warn($"GetEditData({gameName}, {userGameId}): canceled or timed out after HTTP fetch (attempt={attempt + 1})");
                            return null;
                        }

                        bool usedWebView = false;
                        bool wasChallenge = false;

                        if (string.IsNullOrEmpty(response) || LooksLikeClientChallenge(response) || !response.Contains("__NEXT_DATA__"))
                        {
                            bool isChallenge = LooksLikeClientChallenge(response);
                            wasChallenge = isChallenge;
                            Logger.Warn($"GetEditData({gameName}, {userGameId}): Client Challenge or missing __NEXT_DATA__ (attempt={attempt + 1}, isChallenge={isChallenge}, responseLen={response?.Length ?? 0}); trying WebView fallback");
                            Tuple<string, List<HttpCookie>> wv = await Web.DownloadSourceDataWebView(
                                editUrl,
                                cookies,
                                true,
                                CookiesDomains,
                                false,
                                true,
                                null,
                                linkedCts.Token).ConfigureAwait(false);
                            if (linkedCts.IsCancellationRequested)
                            {
                                Logger.Warn($"GetEditData({gameName}, {userGameId}): canceled or timed out during WebView fallback (attempt={attempt + 1})");
                                return null;
                            }

                            if (wv?.Item2 != null && wv.Item2.Count > 0)
                            {
                                PersistHltbWebViewCookies(wv.Item2, "GetEditData WebView");
                            }

                            response = wv?.Item1 ?? string.Empty;
                            usedWebView = true;
                            Common.LogDebug($"GetEditData({gameName}, {userGameId}): WebView responseLen={response.Length}");
                        }

                        if (string.IsNullOrEmpty(response) || !response.Contains("__NEXT_DATA__"))
                        {
                            if (wasChallenge || LooksLikeClientChallenge(response))
                            {
                                Logger.Warn($"GetEditData({gameName}, {userGameId}): still blocked by Client Challenge after WebView fallback");
                                NotifyClientChallengeOnce();
                            }
                            else
                            {
                                Logger.Warn($"No EditData for {gameName} - {userGameId}");
                            }

                            return null;
                        }

                        if (usedWebView)
                        {
                            Logger.Info($"GetEditData({gameName}, {userGameId}): WebView fallback ok");
                        }

                        string jsonData = UtilityTools.GetJsonInString(response, @"<script[ ]?id=""__NEXT_DATA__""[ ]?type=""application/json"">");
                        _ = Serialization.TryFromJson(jsonData, out NEXT_DATA next_data, out Exception parseEx);
                        if (parseEx != null)
                        {
                            Common.LogError(parseEx, false, false, PluginDatabase.PluginName);
                        }

                        if (next_data?.Props?.PageProps?.EditData?.UserId != null)
                        {
                            return next_data.Props.PageProps.EditData;
                        }

                        Logger.Warn($"GetEditData({gameName}, {userGameId}): __NEXT_DATA__ present but EditData.UserId is missing (attempt={attempt + 1})");
                        return null;
                    }
                    catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                    {
                        Logger.Warn($"GetEditData({gameName}, {userGameId}): canceled or timed out (attempt={attempt + 1})");
                        return null;
                    }
                    catch (Exception ex)
                    {
                        if (attempt == 0 && !linkedCts.IsCancellationRequested)
                        {
                            Logger.Warn($"GetEditData({gameName}, {userGameId}): retrying once after error: {ex.Message}");
                            continue;
                        }

                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                        return null;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Loads user stats from the local file.
        /// </summary>
        /// <returns>Returns a <see cref="HltbUserStats"/> object.</returns>
        public HltbUserStats LoadUserData()
        {
            string pathHltbUserStats = Path.Combine(PluginDatabase.Plugin.GetPluginUserDataPath(), "HltbUserStats.json");
            HltbUserStats hltbDataUser = new HltbUserStats();

            if (File.Exists(pathHltbUserStats))
            {
                try
                {
                    if (!Serialization.TryFromJsonFile(pathHltbUserStats, out hltbDataUser))
                    {
                        return new HltbUserStats();
                    }
                    hltbDataUser.TitlesList = hltbDataUser.TitlesList.Where(x => x != null).ToList();
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                }
            }

            return hltbDataUser;
        }

        /// <summary>
        /// Retrieves the user data from HowLongToBeat (async).
        /// </summary>
        /// <returns>Returns a <see cref="HltbUserStats"/> object, or null if not logged in.</returns>
        public async Task<HltbUserStats> GetUserDataAsync()
        {
            if (await GetIsUserLoggedInAsync().ConfigureAwait(false))
            {
                HltbUserStats hltbUserStats = new HltbUserStats
                {
                    Login = UserLogin.IsNullOrEmpty() ? PluginDatabase.UserHltbData.Login : UserLogin,
                    UserId = (UserId == 0) ? PluginDatabase.UserHltbData.UserId : UserId,
                    TitlesList = new List<TitleList>()
                };

                UserGamesList userGamesList = null;
                try { userGamesList = await GetUserGamesList().ConfigureAwait(false); } catch { userGamesList = null; }
                if (userGamesList == null)
                {
                    return null;
                }

                try
                {
                    userGamesList.Data.GamesList.ForEach(x =>
                    {
                        TitleList titleList = GetTitleList(x);
                        hltbUserStats.TitlesList.Add(titleList);
                    });
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                    return null;
                }

                return hltbUserStats;
            }
            else
            {
                API.Instance.Notifications.Add(new NotificationMessage(
                    $"{PluginDatabase.PluginName}-Import-Error",
                    PluginDatabase.PluginName + Environment.NewLine + ResourceProvider.GetString("LOCCommonNotLoggedIn"),
                    NotificationType.Error,
                    () => PluginDatabase.Plugin.OpenSettingsView()
                ));
                return null;
            }
        }

        /// <summary>
        /// Synchronous wrapper for backwards compatibility; runs async method on thread-pool.
        /// </summary>
        public HltbUserStats GetUserData()
        {
            try
            {
                var task = Task.Run(() => GetUserDataAsync());
                if (!task.Wait(SyncRequestTimeoutMs))
                {
                    try { Logger.Warn("GetUserData timed out"); } catch { }
                    return null;
                }
                return task.Result;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, false, PluginDatabase?.PluginName); } catch { }
                return null;
            }
        }

        /// <summary>
        /// Resolves an existing submission ID from a single user games list fetch, distinguishing
        /// <see cref="HltbSubmissionLookupStatus.NotFound"/> from <see cref="HltbSubmissionLookupStatus.Failed"/>.
        /// </summary>
        /// <param name="gameId">HowLongToBeat game ID.</param>
        /// <param name="preferredUserGameId">Optional locally cached user submission ID to check first.</param>
        /// <param name="cancellationToken">Cancellation token bound to the caller timeout.</param>
        /// <returns>A tri-state <see cref="HltbSubmissionLookupResult"/>.</returns>
        public Task<HltbSubmissionLookupResult> ResolveExistingSubmissionIdAsync(string gameId, string preferredUserGameId = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            return ResolveExistingSubmissionIdCoreAsync(gameId, preferredUserGameId, null, cancellationToken);
        }

        private async Task<HltbSubmissionLookupResult> ResolveExistingSubmissionIdCoreAsync(
            string gameId,
            string preferredUserGameId,
            Action onClientChallenge,
            CancellationToken cancellationToken)
        {
            try
            {
                (UserGamesList ug, bool isClientChallenge) = await GetUserGamesListWithStatusAsync(cancellationToken, onClientChallenge).ConfigureAwait(false);
                if (ug?.Data?.GamesList == null)
                {
                    return new HltbSubmissionLookupResult
                    {
                        Status = HltbSubmissionLookupStatus.Failed,
                        IsClientChallenge = isClientChallenge
                    };
                }

                if (!preferredUserGameId.IsNullOrEmpty())
                {
                    GamesList preferredMatch = ug.Data.GamesList.Find(x => x != null && x.Id > 0 && x.Id.ToString().IsEqual(preferredUserGameId) && x.GameId.ToString().IsEqual(gameId));
                    if (preferredMatch != null)
                    {
                        Common.LogDebug($"ResolveExistingSubmissionId: matched preferredUserGameId={preferredUserGameId} for gameId={gameId}");
                        return new HltbSubmissionLookupResult
                        {
                            Status = HltbSubmissionLookupStatus.Found,
                            SubmissionId = preferredMatch.Id.ToString()
                        };
                    }
                }

                GamesList gameMatch = ug.Data.GamesList.Find(x => x != null && x.Id > 0 && x.GameId.ToString().IsEqual(gameId));
                if (gameMatch != null)
                {
                    Common.LogDebug($"ResolveExistingSubmissionId: matched gameId={gameId} -> submissionId={gameMatch.Id}");
                    return new HltbSubmissionLookupResult
                    {
                        Status = HltbSubmissionLookupStatus.Found,
                        SubmissionId = gameMatch.Id.ToString()
                    };
                }

                Common.LogDebug($"ResolveExistingSubmissionId: no existing entry for gameId={gameId} (checked {ug.Data.GamesList.Count} entries)");
                return new HltbSubmissionLookupResult
                {
                    Status = HltbSubmissionLookupStatus.NotFound
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Logger.Warn($"ResolveExistingSubmissionId({gameId}): canceled");
                return new HltbSubmissionLookupResult
                {
                    Status = HltbSubmissionLookupStatus.Failed
                };
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return new HltbSubmissionLookupResult
                {
                    Status = HltbSubmissionLookupStatus.Failed
                };
            }
        }

        /// <summary>
        /// Synchronous wrapper for <see cref="ResolveExistingSubmissionIdAsync"/>.
        /// </summary>
        /// <param name="gameId">HowLongToBeat game ID.</param>
        /// <param name="preferredUserGameId">Optional locally cached user submission ID to check first.</param>
        /// <returns>A tri-state <see cref="HltbSubmissionLookupResult"/>.</returns>
        public HltbSubmissionLookupResult ResolveExistingSubmissionId(string gameId, string preferredUserGameId = null)
        {
            int sawClientChallenge = 0;
            if (!TaskHelpers.TryRunSyncWithTimeout(
                ct => ResolveExistingSubmissionIdCoreAsync(
                    gameId,
                    preferredUserGameId,
                    () => Interlocked.Exchange(ref sawClientChallenge, 1),
                    ct),
                out HltbSubmissionLookupResult result,
                SyncRequestTimeoutMs,
                CancellationToken.None,
                Logger) || result == null)
            {
                bool isChallenge = Volatile.Read(ref sawClientChallenge) == 1;
                Logger.Warn($"ResolveExistingSubmissionId({gameId}) timed out or failed after {SyncRequestTimeoutMs}ms (isChallenge={isChallenge})");
                return new HltbSubmissionLookupResult
                {
                    Status = HltbSubmissionLookupStatus.Failed,
                    IsClientChallenge = isChallenge
                };
            }

            return result;
        }

        /// <summary>
        /// Finds the existing user game ID for a given game ID (async).
        /// </summary>
        public async Task<string> FindIdExistingAsync(string gameId)
        {
            try
            {
                var ug = await GetUserGamesList().ConfigureAwait(false);
                return ug?.Data?.GamesList?.Find(x => x.GameId.ToString().IsEqual(gameId))?.Id.ToString() ?? null;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, true, PluginDatabase.PluginName);
                return null;
            }
        }

        /// <summary>
        /// Synchronous wrapper for backwards compatibility.
        /// </summary>
        public string FindIdExisting(string gameId)
        {
            try
            {
                var task = Task.Run(() => FindIdExistingAsync(gameId));
                if (!task.Wait(SyncRequestTimeoutMs))
                {
                    try { Logger.Warn($"FindIdExisting({gameId}) timed out"); } catch { }
                    return null;
                }
                return task.Result;
            }
            catch (Exception ex)
            {
                try { Common.LogError(ex, false, true, PluginDatabase.PluginName); } catch { }
                return null;
            }
        }

        /// <summary>
        /// Synchronous helper: get TitleList for a specific game id from user data.
        /// </summary>
        public TitleList GetUserData(string gameId)
        {
            try
            {
                var task = Task.Run(() => GetUserDataAsync());
                if (!task.Wait(SyncRequestTimeoutMs))
                {
                    try { Logger.Warn($"GetUserData (sync) timed out"); } catch { }
                    return null;
                }
                var userData = task.Result;
                return userData?.TitlesList?.Find(x => x.Id == gameId);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public bool EditIdExist(string userGameId)
        {
            try
            {
                var task = Task.Run(() => GetUserGamesList());
                if (!task.Wait(SyncRequestTimeoutMs))
                {
                    try { Logger.Warn($"EditIdExist({userGameId}) timed out"); } catch { }
                    return false;
                }
                var ug = task.Result;
                return ug?.Data?.GamesList?.Find(x => x.Id.ToString().IsEqual(userGameId))?.Id != null;
            }
            catch
            {
                return false;
            }
        }

        #endregion


        /// <summary>
        /// Builds a localized detail message for a failed profile submission.
        /// </summary>
        /// <param name="statusCode">HTTP status code returned by the submit endpoint (0 when unavailable).</param>
        /// <param name="response">Raw response body, used to extract server-side error messages.</param>
        /// <returns>Localized detail text shown in the user notification.</returns>
        private string BuildSubmitFailureDetail(int statusCode, string response)
        {
            if (statusCode == 401 || statusCode == 403)
            {
                return ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitUnauthorized");
            }

            string serverMessage = GetSubmitResponseErrorMessage(response);
            if (!serverMessage.IsNullOrEmpty())
            {
                return serverMessage;
            }

            if (statusCode > 0)
            {
                return string.Format(ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitHttpStatus"), statusCode);
            }

            return ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitNoResponse");
        }

        /// <summary>
        /// Extracts an error message from a HowLongToBeat submit API JSON response, when present.
        /// </summary>
        /// <param name="response">Raw JSON response body.</param>
        /// <returns>Server error text, or <c>null</c> when none could be parsed.</returns>
        private static string GetSubmitResponseErrorMessage(string response)
        {
            if (response.IsNullOrEmpty())
            {
                return null;
            }

            try
            {
                if (Serialization.TryFromJson(response, out dynamic respObj) && respObj != null)
                {
                    if (respObj.error != null)
                    {
                        try
                        {
                            return respObj.error[0]?.ToString() ?? respObj.error.ToString();
                        }
                        catch
                        {
                            return respObj.error.ToString();
                        }
                    }

                    if (respObj.errors != null)
                    {
                        return respObj.errors.ToString();
                    }
                }
            }
            catch { }

            return null;
        }

        /// <summary>
        /// Shows a user-facing notification when a HowLongToBeat profile submission fails.
        /// </summary>
        /// <param name="game">Playnite game associated with the failed submission.</param>
        /// <param name="detailMessage">Localized detail shown below the summary line.</param>
        /// <param name="openSettings">When <c>true</c>, clicking the notification opens plugin settings.</param>
        private void NotifySubmitError(Game game, string detailMessage, bool openSettings = false)
        {
            string summary = string.Format(ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitFailed"), game.Name);
            string message = PluginDatabase.PluginName + Environment.NewLine + summary;
            if (!detailMessage.IsNullOrEmpty())
            {
                message += Environment.NewLine + detailMessage;
            }

            Action openSettingsAction = null;
            if (openSettings)
            {
                openSettingsAction = () => PluginDatabase.Plugin.OpenSettingsView();
            }

            API.Instance.Notifications.Add(new NotificationMessage(
                $"{PluginDatabase.PluginName}-{game.Id}-SubmitError-{Guid.NewGuid()}",
                message,
                NotificationType.Error,
                openSettingsAction
            ));
        }

        /// <summary>
        /// Submits the current game data to the HowLongToBeat website.
        /// Ensures session cookies (<c>hltb_alive</c>) are present, sends <c>Origin</c>/<c>Referer</c> headers,
        /// and surfaces localized errors for HTTP failures or missing session state.
        /// </summary>
        /// <param name="game">The Playnite game object.</param>
        /// <param name="editData">The data to submit.</param>
        /// <returns><c>true</c> when submission succeeds; otherwise <c>false</c>.</returns>
        public async Task<bool> ApiSubmitData(Game game, EditData editData)
        {
            if (GetIsUserLoggedIn() && editData.UserId != 0 && editData.GameId != 0)
            {
                try
                {
                    List<HttpCookie> cookies = await GetCookiesForSubmitAsync(editData.SubmissionId).ConfigureAwait(false);
                    if (!HasHltbSessionCookies(cookies))
                    {
                        Logger.Warn("ApiSubmitData: hltb_alive cookie missing after session refresh");
                        NotifySubmitError(game, ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitSessionCookies"), openSettings: true);
                        return false;
                    }

                    string payload = Serialization.ToJson(editData);
                    string referer = editData.SubmissionId > 0
                        ? string.Format(UrlPostDataEdit, editData.SubmissionId)
                        : UrlBase + "/submit";
                    List<KeyValuePair<string, string>> submitHeaders = new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("Origin", UrlBase),
                        new KeyValuePair<string, string>("Referer", referer)
                    };

                    Common.LogDebug($"ApiSubmitData: POST {UrlPostData} submissionId={editData.SubmissionId} referer={referer}");

                    (string response, int statusCode) = await PostJson(UrlPostData, payload, cookies, submitHeaders);

                    if (statusCode < 200 || statusCode >= 300)
                    {
                        bool openSettings = statusCode == 401 || statusCode == 403;
                        NotifySubmitError(game, BuildSubmitFailureDetail(statusCode, response), openSettings);
                        Logger.Warn($"ApiSubmitData failed for game {game.Id}: HTTP {statusCode}");
                        return false;
                    }

                    if (string.IsNullOrEmpty(response))
                    {
                        NotifySubmitError(game, BuildSubmitFailureDetail(statusCode, response));
                        Logger.Warn($"ApiSubmitData: empty response when posting data for game {game.Id}");
                        return false;
                    }

                    if (LooksLikeClientChallenge(response) || !LooksLikeJson(response))
                    {
                        try { Logger.Warn($"ApiSubmitData: Client Challenge or non-JSON body for game {game.Id}; retrying POST via WebView"); } catch { }
                        (string webViewResponse, int webViewStatus) = await PostSubmitViaWebViewAsync(payload, referer).ConfigureAwait(false);
                        bool webViewHttpOk = webViewStatus >= 200 && webViewStatus < 300;
                        if (webViewHttpOk
                            && !string.IsNullOrEmpty(webViewResponse)
                            && !webViewResponse.StartsWith("ERROR:", StringComparison.Ordinal)
                            && LooksLikeJson(webViewResponse)
                            && !LooksLikeClientChallenge(webViewResponse))
                        {
                            response = webViewResponse;
                            try { Logger.Info($"ApiSubmitData: WebView POST ok for game {game.Id} status={webViewStatus}"); } catch { }
                        }
                        else if (webViewStatus > 0 && !webViewHttpOk && !LooksLikeClientChallenge(webViewResponse))
                        {
                            bool openSettings = webViewStatus == 401 || webViewStatus == 403;
                            NotifySubmitError(game, BuildSubmitFailureDetail(webViewStatus, webViewResponse), openSettings);
                            Logger.Warn($"ApiSubmitData: WebView POST failed for game {game.Id}: HTTP {webViewStatus}");
                            return false;
                        }
                        else if (LooksLikeClientChallenge(response) || LooksLikeClientChallenge(webViewResponse))
                        {
                            try { Logger.Warn($"ApiSubmitData: still blocked by Client Challenge after WebView POST for game {game.Id} (status={webViewStatus})"); } catch { }
                            NotifyClientChallengeOnce();
                            return false;
                        }
                        else
                        {
                            NotifySubmitError(game, BuildSubmitFailureDetail(webViewStatus, webViewResponse));
                            Logger.Warn($"ApiSubmitData: WebView POST returned non-JSON or error for game {game.Id} (status={webViewStatus}, responseLen={webViewResponse?.Length ?? 0})");
                            return false;
                        }
                    }

                    try
                    {
                        bool success = false;
                        _ = Serialization.TryFromJson(response, out dynamic respObj);
                        if (respObj != null)
                        {
                            try
                            {
                                string msg = GetSubmitResponseErrorMessage(response);
                                if (!msg.IsNullOrEmpty())
                                {
                                    NotifySubmitError(game, msg);
                                    Logger.Warn($"ApiSubmitData error for game {game.Id}: {msg}");
                                }
                                else
                                {
                                    success = true;
                                }
                            }
                            catch (Exception ex)
                            {
                                Common.LogError(ex, false, false, PluginDatabase.PluginName);
                            }
                        }
                        else
                        {
                            NotifySubmitError(game, ResourceProvider.GetString("LOCHowLongToBeatErrorSubmitNoResponse"));
                            Logger.Warn($"ApiSubmitData: could not parse JSON response for game {game.Id}");
                            return false;
                        }

                        if (success)
                        {
                            PluginDatabase.RefreshUserData(editData.GameId.ToString());
                            return true;
                        }

                        return false;
                    }
                    catch (Exception ex)
                    {
                        Common.LogError(ex, false, true, PluginDatabase.PluginName);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    Common.LogError(ex, false, true, PluginDatabase.PluginName);
                    return false;
                }
            }
            else
            {
                API.Instance.Notifications.Add(new NotificationMessage(
                    $"{PluginDatabase.PluginName}-DataUpdate-Error",
                    PluginDatabase.PluginName + Environment.NewLine + ResourceProvider.GetString("LOCCommonNotLoggedIn"),
                    NotificationType.Error,
                    () => PluginDatabase.Plugin.OpenSettingsView()
                ));
                return false;
            }
        }

        /// <summary>
        /// Try to extract script src URLs using HtmlAgilityPack via reflection. Returns null on failure.
        /// Reflection is used because HAP is an optional dependency for the host application.
        /// </summary>
        private List<string> ExtractScriptUrlsWithHap(string html)
        {
            if (!HapAvailable || HapDocType == null || string.IsNullOrEmpty(html))
            {
                return null;
            }

            try
            {
                // Create HtmlDocument instance
                dynamic doc = Activator.CreateInstance(HapDocType);
                var loadHtml = HapDocType.GetMethod("LoadHtml");
                loadHtml.Invoke(doc, new object[] { html });

                var documentNode = HapDocType.GetProperty("DocumentNode").GetValue(doc);
                var selectNodes = documentNode.GetType().GetMethod("SelectNodes", new Type[] { typeof(string) });
                var nodes = selectNodes.Invoke(documentNode, new object[] { "//script[@src]" }) as System.Collections.IEnumerable;
                if (nodes == null) return new List<string>();

                var urls = new List<string>();
                foreach (var node in nodes)
                {
                    try
                    {
                        var attrsProp = node.GetType().GetProperty("Attributes");
                        if (attrsProp == null) continue;
                        var attrs = attrsProp.GetValue(node);
                        if (attrs == null) continue;
                        var getAttr = attrs.GetType().GetMethod("Get", new Type[] { typeof(string) });
                        if (getAttr == null) continue;
                        var srcAttr = getAttr.Invoke(attrs, new object[] { "src" });
                        if (srcAttr != null)
                        {
                            var valProp = srcAttr.GetType().GetProperty("Value");
                            var val = valProp != null ? valProp.GetValue(srcAttr) as string : null;
                            if (!string.IsNullOrEmpty(val)) urls.Add(val);
                        }
                    }
                    catch { /* ignore per-node errors */ }
                }

                return urls;
            }
            catch (Exception ex)
            {
                try { Logger.Warn(ex, "HLTB: HtmlAgilityPack reflection extraction failed"); } catch { }
                return null;
            }
        }

        /// <summary>
        /// Posts a JSON payload to the specified URL, optionally with cookies and extra request headers.
        /// </summary>
        /// <param name="url">Target URL.</param>
        /// <param name="payload">JSON request body.</param>
        /// <param name="cookies">Optional cookies attached to the request.</param>
        /// <param name="requestHeaders">Optional extra headers (for example <c>Origin</c> and <c>Referer</c>).</param>
        /// <param name="cancellationToken">Cancellation token for the HTTP request.</param>
        /// <returns>
        /// A tuple containing the response body and HTTP status code.
        /// Status code is <c>0</c> when the request could not be sent.
        /// </returns>
        private async Task<(string body, int statusCode)> PostJson(
            string url,
            string payload,
            List<HttpCookie> cookies = null,
            IEnumerable<KeyValuePair<string, string>> requestHeaders = null,
            CancellationToken cancellationToken = default)
        {
            try
            {
                HttpClientHandler handler = null;
                if (cookies != null)
                {
                    try
                    {
                        var mi = typeof(CommonPluginsShared.Web).GetMethod("CreateCookiesContainer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                        if (mi != null)
                        {
                            var container = mi.Invoke(null, new object[] { cookies }) as CookieContainer;
                            handler = new HttpClientHandler { CookieContainer = container };
                        }
                    }
                    catch { handler = new HttpClientHandler(); }
                }

                HttpClient client = null;
                bool disposeClient = false;
                try
                {
                    if (handler != null)
                    {
                        client = new HttpClient(handler)
                        {
                            Timeout = System.Threading.Timeout.InfiniteTimeSpan
                        };
                        disposeClient = true;
                    }
                    else
                    {
                        // Reuse the shared instance-level httpClient to avoid socket exhaustion
                        client = httpClient ?? new HttpClient();
                        disposeClient = false;
                    }

                    using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                    {
                        request.Content = new StringContent(payload ?? string.Empty, Encoding.UTF8, "application/json");

                        if (handler != null)
                        {
                            try { request.Headers.TryAddWithoutValidation("User-Agent", Web.UserAgent); } catch { }
                            try { request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01"); } catch { }
                        }

                        if (requestHeaders != null)
                        {
                            foreach (KeyValuePair<string, string> header in requestHeaders)
                            {
                                if (string.IsNullOrWhiteSpace(header.Key) || header.Value == null)
                                {
                                    continue;
                                }

                                try { request.Headers.TryAddWithoutValidation(header.Key, header.Value); } catch { }
                            }
                        }

                        await WaitForHttpRateLimitAsync("POST json", url, cancellationToken).ConfigureAwait(false);
                        using (var resp = await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                        {
                            int statusCode = (int)resp.StatusCode;
                            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false) ?? string.Empty;

                            if (!resp.IsSuccessStatusCode)
                            {
                                try { Logger.Warn($"HTTP {statusCode} posting to {url}"); } catch { }
                            }

                            return (body, statusCode);
                        }
                    }
                }
                finally
                {
                    if (disposeClient && client != null)
                    {
                        try { client.Dispose(); } catch { }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return (string.Empty, 0);
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, $"Error posting to {url}");
                return (string.Empty, 0);
            }
        }

        /// <summary>
        /// Posts JSON payload using shared HttpClient and returns tuple (responseBody, statusCode, retryAfterHeader).
        /// This is a local replacement for CommonPluginsShared.Web.PostJsonWithSharedClientWithStatus when the submodule isn't available.
        /// </summary>
        private async Task<(string body, int status, string retry)> PostJsonWithSharedClientWithStatus(string url, string payload, List<HttpHeader> headers = null, CancellationToken cancellationToken = default, bool skipRateLimitWait = false)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    request.Content = new StringContent(payload ?? string.Empty, Encoding.UTF8, "application/json");

                    if (headers != null)
                    {
                        foreach (var h in headers)
                        {
                            try
                            {
                                // Try to add to request headers; if invalid, try content headers
                                if (!request.Headers.TryAddWithoutValidation(h.Key, h.Value))
                                {
                                    try { request.Content?.Headers.TryAddWithoutValidation(h.Key, h.Value); } catch { }
                                }
                            }
                            catch { }
                        }
                    }

                    if (!skipRateLimitWait)
                    {
                        await WaitForHttpRateLimitAsync("POST shared json", url, cancellationToken).ConfigureAwait(false);
                    }
                    using (var resp = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        int status = (int)resp.StatusCode;
                        string retry = null;
                        try
                        {
                            if (resp.Headers.TryGetValues("Retry-After", out var vals))
                            {
                                retry = vals.FirstOrDefault();
                            }
                        }
                        catch { }

                        string body = string.Empty;
                        try { body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false); } catch { body = string.Empty; }

                        if (!resp.IsSuccessStatusCode)
                        {
                            try { Logger.Warn($"HTTP {status} posting to {url}"); } catch { }
                        }

                        return (body, status, retry);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Common.LogError(ex, false, $"Error posting to {url}");
                return (string.Empty, 0, (string)null);
            }
        }
        private static readonly Regex _scriptSrcRegex = new Regex("<script[^>]*src=[\\\"']([^\\\"']+)[\\\"'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static Regex MyRegex() => _scriptSrcRegex;
    }
}
