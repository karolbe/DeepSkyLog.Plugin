using System;
using DeepSkyLog.NINAPlugin;
using Xunit;

namespace DeepSkyLog.Plugin.Tests {

    public class ServerReplyTests {

        [Fact]
        public void AJsonReplyCounts() {
            Assert.True(ServerReply.IsApiJson("application/json", "{\"success\":true}"));
        }

        [Fact]
        public void AWebPageWithA200DoesNotCount() {
            // What an older DeepSkyLog sends for an address it doesn't know: its app page.
            Assert.False(ServerReply.IsApiJson("text/html", "<!doctype html><html>"));
        }

        [Fact]
        public void WithoutAContentTypeTheBodyDecides() {
            Assert.True(ServerReply.IsApiJson(null, "  {\"commands\":[]}"));
            Assert.False(ServerReply.IsApiJson(null, "<html>"));
        }

        [Fact]
        public void AnEmptyReplyWithoutAContentTypeCounts() {
            // 204 No Content, or a 200 with no body: stored, and not a web page.
            Assert.True(ServerReply.IsApiJson(null, ""));
            Assert.True(ServerReply.IsApiJson(null, null));
            Assert.False(ServerReply.IsApiJson("text/html", ""));
        }

        [Fact]
        public void OneFailedFrameIsNotAnOutage() {
            DateTime now = new(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
            var tracker = new OutageTracker(TimeSpan.FromMinutes(5), () => now);

            Assert.False(tracker.Failed());
            now = now.AddMinutes(4);
            Assert.False(tracker.Failed());
            now = now.AddMinutes(1);
            Assert.True(tracker.Failed());
        }

        [Fact]
        public void ADeliveredFrameEndsTheOutage() {
            DateTime now = new(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
            var tracker = new OutageTracker(TimeSpan.FromMinutes(5), () => now);

            tracker.Failed();
            now = now.AddMinutes(10);
            Assert.True(tracker.Succeeded());
            Assert.Null(tracker.FailingSinceUtc);
            Assert.False(tracker.Succeeded());

            // The next failure starts a new grace period.
            Assert.False(tracker.Failed());
        }
    }
}
