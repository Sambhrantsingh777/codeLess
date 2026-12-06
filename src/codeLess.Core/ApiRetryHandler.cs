using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Net;

namespace codeLess.Studio
{
    public static class ApiRetryHandler
    {
        public static Func<int, CancellationToken, Task> DelayTaskAsync = (ms, ct) => Task.Delay(ms, ct);
        public static Action<int, int> OnRetryStatus = null; // (seconds, attempt)

        public static async Task<string> ExecuteWithRetriesAsync(Func<Task<string>> apiCall, Func<bool> isCancelled = null, CancellationToken cancellationToken = default(CancellationToken))
        {
            int attempt = 1;
            int maxAttempts = 5;

            while (true)
            {
                if (isCancelled != null && isCancelled()) break;
                cancellationToken.ThrowIfCancellationRequested();

                int delayMsToWait = 0;
                try
                {
                    return await apiCall();
                }
                catch (Exception ex)
                {
                    if (attempt >= maxAttempts || cancellationToken.IsCancellationRequested || (isCancelled != null && isCancelled()))
                        throw;

                    int delayMs = GetDelayMs(ex, attempt);
                    if (delayMs < 0) throw; // Not retryable

                    if (OnRetryStatus != null)
                    {
                        OnRetryStatus(delayMs / 1000, attempt);
                    }
                    delayMsToWait = delayMs;
                }
                
                if (delayMsToWait > 0)
                {
                    if (DelayTaskAsync != null)
                    {
                        try {
                            int remaining = delayMsToWait;
                            while (remaining > 0)
                            {
                                if (isCancelled != null && isCancelled()) break;
                                cancellationToken.ThrowIfCancellationRequested();
                                int slice = Math.Min(200, remaining);
                                await DelayTaskAsync(slice, cancellationToken);
                                remaining -= slice;
                            }
                        } catch (OperationCanceledException) {
                            if (isCancelled != null && isCancelled()) break;
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                    }
                    attempt++;
                }
            }
            return null;
        }

        private static int GetDelayMs(Exception ex, int attempt)
        {
            int delay = -1;
            // Rymiq AI errors are classified by the protocol: 402/403/413/401 and operator kill switches (503 tier_disabled …)
            // are never retried; 429 waits for Retry-After.
            RymiqApiException rex = ex as RymiqApiException ?? ex.InnerException as RymiqApiException;
            if (rex != null)
            {
                if (!rex.IsRetryable) return -1;
                delay = rex.RetryAfterMs;
                if (delay < 0) delay = 2000 * (int)Math.Pow(2, attempt - 1);
                return Math.Min(delay, 30000);
            }
            var wex = ex as WebException ?? ex.InnerException as WebException;
            if (wex != null && wex.Response != null)
            {
                var resp = wex.Response;
                int status = -1;
                if (resp is HttpWebResponse) status = (int)((HttpWebResponse)resp).StatusCode;
                else {
                    var statusProp = resp.GetType().GetProperty("StatusCode");
                    if (statusProp != null) status = (int)statusProp.GetValue(resp, null);
                }

                // 429, 500, 502, 503, 504, 529
                if (status == 429 || status == 500 || status == 502 || status == 503 || status == 504 || status == 529)
                {
                    string retryAfterMs = resp.Headers["retry-after-ms"];
                    if (!string.IsNullOrEmpty(retryAfterMs))
                    {
                        int ms;
                        if (int.TryParse(retryAfterMs, out ms)) { delay = ms; }
                    }

                    if (delay < 0) {
                        string retryAfter = resp.Headers["retry-after"];
                        if (!string.IsNullOrEmpty(retryAfter))
                        {
                            int s;
                            if (int.TryParse(retryAfter, out s)) { delay = s * 1000; }
                            else {
                                DateTime dt;
                                if (DateTime.TryParse(retryAfter, out dt))
                                {
                                    var span = dt.ToUniversalTime() - DateTime.UtcNow;
                                    if (span.TotalMilliseconds > 0) delay = (int)span.TotalMilliseconds;
                                    else delay = 0;
                                }
                            }
                        }
                    }
                }
                else
                {
                    return -1; // Not retryable status
                }
            }
            else if (ex.Message.IndexOf("overloaded", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // retryable based on body message
            }
            else if (wex != null && wex.Status == WebExceptionStatus.Timeout)
            {
                // timeouts might be retryable
            }
            else
            {
                return -1; // Not a retryable exception
            }

            if (delay < 0) {
                delay = 2000 * (int)Math.Pow(2, attempt - 1);
            }
            
            if (delay > 30000) delay = 30000;
            return delay;
        }
    }
}
