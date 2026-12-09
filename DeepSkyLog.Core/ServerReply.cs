using System;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// Whether a successful HTTP reply really came from the DeepSkyLog API.
    ///
    /// <para>A 200 is not proof: a server without the endpoint (an older DeepSkyLog, the wrong
    /// address), a captive portal or a proxy error page all answer with an HTML page and 200.
    /// Taking that as delivered deletes the frame kept for retry, so a reply only counts when it
    /// is JSON. A reply with neither a body nor a content type (a 204, or an empty 200) is no
    /// web page either, so it counts as the API's answer.</para>
    /// </summary>
    public static class ServerReply {

        public static bool IsApiJson(string mediaType, string body) {
            if (!string.IsNullOrEmpty(mediaType)) {
                return mediaType.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            string trimmed = body?.TrimStart();
            return string.IsNullOrEmpty(trimmed) || trimmed[0] == '{' || trimmed[0] == '[';
        }
    }

    /// <summary>
    /// Tracks how long uploads have been failing, so the user is warned about an outage that
    /// lasts, not about every dropped request. One failed frame during a server restart is
    /// retried quietly; frames failing for longer than <c>grace</c> are worth a notification.
    /// </summary>
    public class OutageTracker {
        private readonly TimeSpan grace;
        private readonly Func<DateTime> clock;
        private readonly object gate = new();
        private DateTime? firstFailureUtc;

        public OutageTracker(TimeSpan grace, Func<DateTime> clock = null) {
            this.grace = grace;
            this.clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>Records a failed delivery. True once failures have lasted at least the grace period.</summary>
        public bool Failed() {
            lock (gate) {
                DateTime now = clock();
                firstFailureUtc ??= now;
                return now - firstFailureUtc.Value >= grace;
            }
        }

        /// <summary>A delivery got through. True if this ends an outage that had been going on.</summary>
        public bool Succeeded() {
            lock (gate) {
                bool wasFailing = firstFailureUtc.HasValue;
                firstFailureUtc = null;
                return wasFailing;
            }
        }

        public DateTime? FailingSinceUtc {
            get { lock (gate) { return firstFailureUtc; } }
        }
    }
}
