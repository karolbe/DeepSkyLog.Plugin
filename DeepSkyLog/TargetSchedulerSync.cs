using DeepSkyLog.NINAPlugin.Properties;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// Sends DeepSkyLog what Target Scheduler holds for the active NINA profile: projects, mosaics
    /// (a project flagged as one, its panels as targets) and per-filter progress.
    ///
    /// <para>Read straight from TS's SQLite database, read-only. The TS author documents the
    /// database as open to outside reads, while TS's HTTP API is a preliminary v0 that is off by
    /// default. Nothing here references TS: with TS absent the database file does not exist and
    /// every tick returns at once.</para>
    ///
    /// <para>Independent of imaging sessions, since projects exist whether or not a sequence runs.
    /// A tick only reads when the database file has changed, and only uploads when what it read
    /// differs from the last upload, so an idle rig costs one file-time check every few minutes.</para>
    /// </summary>
    public class TargetSchedulerSync : IDisposable {

        /// <summary>Where TS keeps its database (TS's Common.PLUGIN_HOME). One file for all profiles.</summary>
        public static readonly string DatabasePath = Environment.ExpandEnvironmentVariables(
            @"%localappdata%\NINA\SchedulerPlugin\schedulerdb.sqlite");

        private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(2);

        /// <summary>
        /// How often to ask for changes queued in DeepSkyLog, while changes are allowed. Short
        /// enough that a change confirmed in the web app lands while the user is still looking.
        /// </summary>
        private static readonly TimeSpan CommandPollInterval = TimeSpan.FromSeconds(60);

        /// <summary>Copies of the database taken before DeepSkyLog changes it; the newest are kept.</summary>
        private const int BackupsKept = 3;
        private const string BackupPrefix = "schedulerdb-deepskylog-backup-";

        /// <summary>
        /// Resent this often even when unchanged, so a snapshot the server lost (or never stored,
        /// when it only gained the endpoint later) is replaced without waiting for TS to change.
        /// </summary>
        private static readonly TimeSpan ResendInterval = TimeSpan.FromHours(6);

        /// <summary>
        /// Pause after the server says it has no such route or will not take it. Neither changes
        /// minute to minute, and asking every tick would put an error in the log all night.
        /// </summary>
        private static readonly TimeSpan RefusedBackoff = TimeSpan.FromHours(1);

        private static readonly HttpClient client =
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) }.WithIdentity();

        private static readonly JsonSerializerSettings SerializerSettings = new() {
            NullValueHandling = NullValueHandling.Ignore
        };

        private readonly IProfileService profileService;
        private readonly ICameraMediator cameraMediator;

        // The camera's size in pixels, remembered from when it was last connected: NINA only
        // reports it for a connected camera, and a snapshot may go out while it is not.
        private int? lastWidthPx;
        private int? lastHeightPx;
        private readonly SemaphoreSlim gate = new(1, 1);
        private Timer timer;
        private Timer commandTimer;
        private int disposed;
        private readonly SemaphoreSlim commandGate = new(1, 1);

        // Changes already backed up for: one whose result fails to reach DeepSkyLog is fetched
        // again every minute, and a backup on each fetch would soon prune the copy taken before
        // it was applied. Only touched under commandGate.
        private readonly HashSet<long> backedUpCommandIds = new();

        // What the last successful upload was, so an unchanged database is not read or sent again.
        private DateTime lastReadFileTimeUtc;
        private string lastReadKey;
        private string lastSentFingerprint;
        private string lastSentKey;
        private DateTime lastSentUtc;
        private DateTime pausedUntilUtc;

        // Each problem is logged when it first appears rather than every tick.
        private string lastProblem;
        private bool newerSchemaNoted;

        public TargetSchedulerSync(IProfileService profileService, ICameraMediator cameraMediator) {
            this.profileService = profileService;
            this.cameraMediator = cameraMediator;
            if (profileService != null) {
                profileService.ProfileChanged += OnProfileChanged;
            }
        }

        public void Start() {
            timer = new Timer(_ => { _ = SyncAsync(); }, null, FirstCheckDelay, CheckInterval);
            commandTimer = new Timer(_ => { _ = ApplyCommandsAsync(); }, null, FirstCheckDelay, CommandPollInterval);
        }

        /// <summary>Checks now rather than at the next tick, e.g. right after sign-in.</summary>
        public void RequestSync() {
            pausedUntilUtc = DateTime.MinValue;
            _ = SyncAsync();
        }

        private void OnProfileChanged(object sender, EventArgs e) {
            // A different profile is a different set of TS projects; the key check below would
            // catch it on the next tick anyway, this just does not wait two minutes.
            _ = SyncAsync();
        }

        private async Task SyncAsync() {
            if (disposed != 0) return;
            if (!Settings.Default.DeepSkyLogEnabled || !Settings.Default.TargetSchedulerSyncEnabled) return;
            if (DateTime.UtcNow < pausedUntilUtc) return;
            if (!File.Exists(DatabasePath)) return; // No Target Scheduler on this machine.

            string token = TokenStorage.Load();
            if (string.IsNullOrEmpty(token)) return;

            var profile = profileService?.ActiveProfile;
            if (profile == null) return;
            string profileId = profile.Id.ToString();

            if (!await gate.WaitAsync(0)) return; // Previous sync still running.
            try {
                // Keyed on account as well as profile: after signing in as someone else the
                // snapshot belongs in their account too, even if TS has not changed.
                // Equipment too: DeepSkyLog sizes mosaic panels from it, so a change must be sent.
                // Optics too: the camera's size only becomes known once it connects, and that alone
                // is worth a resend because DeepSkyLog sizes mosaic panels from it.
                TsOptics optics = ReadOptics(profile);
                string key = $"{profileId}|{token.GetHashCode()}|{Settings.Default.SelectedEquipmentId}|"
                             + $"{optics?.FocalLengthMm}|{optics?.PixelSizeUm}|{optics?.WidthPx}|{optics?.HeightPx}";
                DateTime fileTime = File.GetLastWriteTimeUtc(DatabasePath);
                bool resendDue = DateTime.UtcNow - lastSentUtc > ResendInterval;
                if (fileTime == lastReadFileTimeUtc && key == lastReadKey && key == lastSentKey && !resendDue) {
                    return;
                }

                TargetSchedulerSnapshot snapshot = ReadSnapshot(profileId);
                if (snapshot == null) return;
                snapshot.ProfileName = profile.Name;
                snapshot.WritesEnabled = Settings.Default.TargetSchedulerWritesEnabled;
                snapshot.Optics = optics;
                lastReadFileTimeUtc = fileTime;
                lastReadKey = key;

                string fingerprint = TargetSchedulerReader.Fingerprint(snapshot);
                if (fingerprint == lastSentFingerprint && key == lastSentKey && !resendDue) {
                    return; // The file changed, but not in anything we report (e.g. grading data).
                }

                snapshot.ClientVersion = ClientIdentity.ClientVersionString;
                snapshot.SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (await PostAsync(snapshot, token)) {
                    lastSentFingerprint = fingerprint;
                    lastSentKey = key;
                    lastSentUtc = DateTime.UtcNow;
                    lastProblem = null;
                }
            } catch (Exception ex) {
                Problem($"DeepSkyLog could not sync Target Scheduler projects: {ex}", warning: true);
            } finally {
                gate.Release();
            }
        }

        /// <summary>
        /// Focal length and pixel size from the active NINA profile, sensor size from the camera.
        /// The same inputs NINA's Framing Assistant uses to size the mosaic panels it hands to
        /// Target Scheduler.
        /// </summary>
        private TsOptics ReadOptics(NINA.Profile.Interfaces.IProfile profile) {
            try {
                var info = cameraMediator?.GetInfo();
                if (info != null && info.Connected && info.XSize > 0 && info.YSize > 0) {
                    lastWidthPx = info.XSize;
                    lastHeightPx = info.YSize;
                }
                double focal = profile.TelescopeSettings.FocalLength;
                double pixel = profile.CameraSettings.PixelSize;
                return new TsOptics {
                    FocalLengthMm = focal > 0 && !double.IsNaN(focal) ? focal : null,
                    PixelSizeUm = pixel > 0 && !double.IsNaN(pixel) ? pixel : null,
                    WidthPx = lastWidthPx,
                    HeightPx = lastHeightPx
                };
            } catch (Exception ex) {
                Logger.Debug($"DeepSkyLog could not read the NINA optics: {ex.Message}");
                return null;
            }
        }

        private TargetSchedulerSnapshot ReadSnapshot(string profileId) {
            // Read Only so this can never write, Pooling off so the file handle is released as soon
            // as the read is done. TS waits up to 5s for a lock; a read takes milliseconds, so it
            // never gets in TS's way. Default Timeout covers the other direction: TS mid-write.
            var builder = new SQLiteConnectionStringBuilder {
                DataSource = DatabasePath,
                ReadOnly = true,
                FailIfMissing = true,
                Pooling = false,
                DefaultTimeout = 5
            };

            using var connection = new SQLiteConnection(builder.ConnectionString);
            connection.Open();

            int version = TargetSchedulerReader.ReadSchemaVersion(connection);
            if (version < TargetSchedulerReader.MinSchemaVersion) {
                Problem($"DeepSkyLog is not syncing Target Scheduler projects: its database is schema v{version}, "
                        + $"and v{TargetSchedulerReader.MinSchemaVersion} or newer (Target Scheduler 5) is needed. "
                        + "Updating Target Scheduler and starting NINA once will upgrade it.", warning: false);
                return null;
            }
            if (version > TargetSchedulerReader.MaxKnownSchemaVersion && !newerSchemaNoted) {
                newerSchemaNoted = true;
                Logger.Debug($"DeepSkyLog: Target Scheduler database is schema v{version}, newer than the "
                             + $"v{TargetSchedulerReader.MaxKnownSchemaVersion} this build was checked against");
            }

            return TargetSchedulerReader.Read(connection, profileId);
        }

        /// <returns>True once the server has the snapshot.</returns>
        private async Task<bool> PostAsync(TargetSchedulerSnapshot snapshot, string token) {
            // The equipment selected in these options is what Target Scheduler shoots with on this
            // rig, so DeepSkyLog can size mosaic panels correctly. Sent like telemetry sends it.
            int equipmentId = Settings.Default.SelectedEquipmentId;
            string url = $"{DeepSkyLogServer.BaseUrl}/api/v1/nina/target-scheduler"
                         + (equipmentId > 0 ? $"?equipment={equipmentId}" : string.Empty);
            string json = JsonConvert.SerializeObject(snapshot, SerializerSettings);

            using var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            HttpResponseMessage response;
            try {
                response = await client.SendAsync(request);
            } catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException) {
                // Offline or timed out: the next tick retries, as nothing was marked sent.
                Problem($"DeepSkyLog could not reach the server to sync Target Scheduler projects: {ex.Message}",
                        warning: false);
                return false;
            }

            using (response) {
                if (response.IsSuccessStatusCode && !await IsDeepSkyLogReplyAsync(response)) {
                    return false;
                }
                if (response.IsSuccessStatusCode) {
                    int targets = 0;
                    foreach (var p in snapshot.Projects) targets += p.Targets.Count;
                    Logger.Debug($"DeepSkyLog synced Target Scheduler: {snapshot.Projects.Count} projects, {targets} targets");
                    return true;
                }

                string body = await response.Content.ReadAsStringAsync();
                switch (DeepSkyLogWatcher.Classify(response.StatusCode)) {
                    case UploadResult.Transient:
                        Problem($"DeepSkyLog Target Scheduler sync returned {(int)response.StatusCode}; will retry", warning: false);
                        break;

                    case UploadResult.Unavailable:
                        // 404: this server has no such endpoint yet. 401: the sign-in has lapsed,
                        // which the frame uploader already tells the user about.
                        pausedUntilUtc = DateTime.UtcNow + RefusedBackoff;
                        Problem($"DeepSkyLog server is not accepting Target Scheduler projects ({(int)response.StatusCode}); "
                                + "will try again in an hour", warning: false);
                        break;

                    default:
                        // 400/403/426: refused, and resending the same thing will not change that.
                        pausedUntilUtc = DateTime.UtcNow + RefusedBackoff;
                        Problem($"DeepSkyLog refused the Target Scheduler projects ({(int)response.StatusCode}): "
                                + $"{DeepSkyLogWatcher.DescribeError(body)}", warning: true);
                        break;
                }
                return false;
            }
        }

        // ------------------------------------------------------------------ changes from DeepSkyLog

        /// <summary>
        /// Fetches the changes queued in DeepSkyLog for this profile and applies them to Target
        /// Scheduler's database, reporting each result back. Only while the user has allowed it in
        /// the plugin options; with it off nothing is even fetched.
        /// </summary>
        private async Task ApplyCommandsAsync() {
            if (disposed != 0) return;
            if (!Settings.Default.DeepSkyLogEnabled || !Settings.Default.TargetSchedulerSyncEnabled
                || !Settings.Default.TargetSchedulerWritesEnabled) return;
            if (DateTime.UtcNow < pausedUntilUtc) return;
            if (!File.Exists(DatabasePath)) return;

            string token = TokenStorage.Load();
            if (string.IsNullOrEmpty(token)) return;
            var profile = profileService?.ActiveProfile;
            if (profile == null) return;
            string profileId = profile.Id.ToString();

            if (!await commandGate.WaitAsync(0)) return;
            try {
                TsCommandList pending = await FetchCommandsAsync(profileId, token);
                if (pending == null || pending.Commands.Count == 0) return;

                // Back up only for changes not seen before; the ids still queued are all that
                // needs remembering, since a change that has left the queue does not come back.
                var pendingIds = new HashSet<long>(pending.Commands.Select(c => c.Id));
                if (!pendingIds.IsSubsetOf(backedUpCommandIds)) {
                    BackupDatabase();
                }
                backedUpCommandIds.Clear();
                backedUpCommandIds.UnionWith(pendingIds);

                int applied = 0;
                foreach (TsCommand command in pending.Commands) {
                    TsWriteResult result;
                    if (!string.Equals(command.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)) {
                        result = TsWriteResult.Fail("Queued for a different NINA profile");
                    } else {
                        try {
                            using var connection = OpenForWrite();
                            result = TargetSchedulerWriter.Apply(connection, command);
                        } catch (Exception ex) {
                            result = TsWriteResult.Fail($"Could not change the Target Scheduler database: {ex.Message}");
                        }
                    }

                    if (result.Success) {
                        applied++;
                        Logger.Info($"DeepSkyLog changed Target Scheduler (change {command.Id}): {result.Message}");
                        // TS's Target Management screen does not watch its database, so it keeps
                        // showing the old values until reopened; scheduling uses the new ones at once.
                        NINA.Core.Utility.Notification.Notification.ShowInformation(
                            $"DeepSkyLog changed Target Scheduler: {result.Message}. Reopen Target "
                            + "Management to see it; scheduling already uses the new values.");
                    } else {
                        Logger.Warning($"DeepSkyLog could not change Target Scheduler (change {command.Id}): {result.Message}");
                        NINA.Core.Utility.Notification.Notification.ShowWarning(
                            $"DeepSkyLog could not change Target Scheduler: {result.Message}");
                    }
                    await ReportResultAsync(command.Id, result, token);
                }

                if (applied > 0) {
                    // Show the result in the web app now rather than at the next two-minute tick.
                    lastReadFileTimeUtc = DateTime.MinValue;
                    _ = SyncAsync();
                }
            } catch (Exception ex) {
                Problem($"DeepSkyLog could not apply Target Scheduler changes: {ex}", warning: true);
            } finally {
                commandGate.Release();
            }
        }

        private static SQLiteConnection OpenForWrite() {
            var builder = new SQLiteConnectionStringBuilder {
                DataSource = DatabasePath,
                FailIfMissing = true,
                Pooling = false,
                // TS holds its own write lock for at most a moment; wait for it rather than fail.
                DefaultTimeout = 15
            };
            var connection = new SQLiteConnection(builder.ConnectionString);
            connection.Open();
            return connection;
        }

        /// <summary>
        /// A consistent copy of the database before changing it, using SQLite's own backup so a
        /// write Target Scheduler makes mid-copy cannot tear it. TS keeps its own startup backups;
        /// these cover the changes made from DeepSkyLog between restarts.
        /// </summary>
        private static void BackupDatabase() {
            string directory = Path.GetDirectoryName(DatabasePath);
            string target = Path.Combine(directory, $"{BackupPrefix}{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.sqlite");
            using (var source = new SQLiteConnection(new SQLiteConnectionStringBuilder {
                DataSource = DatabasePath, ReadOnly = true, FailIfMissing = true, Pooling = false
            }.ConnectionString))
            using (var copy = new SQLiteConnection(new SQLiteConnectionStringBuilder {
                DataSource = target, Pooling = false
            }.ConnectionString)) {
                source.Open();
                copy.Open();
                source.BackupDatabase(copy, "main", "main", -1, null, 0);
            }

            var old = new DirectoryInfo(directory).GetFiles($"{BackupPrefix}*.sqlite");
            Array.Sort(old, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = BackupsKept; i < old.Length; i++) {
                try { old[i].Delete(); } catch (IOException) { /* in use; next time */ }
            }
        }

        /// <summary>
        /// A 200 from a server without these endpoints (a DeepSkyLog release that predates Target
        /// Scheduler support, or the wrong address) is its web page, not an answer. Treated like a
        /// 404: nothing was stored, and asking again within the hour will not change that.
        /// </summary>
        private async Task<bool> IsDeepSkyLogReplyAsync(HttpResponseMessage response) {
            string body = await response.Content.ReadAsStringAsync();
            if (ServerReply.IsApiJson(response.Content.Headers.ContentType?.MediaType, body)) return true;
            NotDeepSkyLog();
            return false;
        }

        private void NotDeepSkyLog() {
            pausedUntilUtc = DateTime.UtcNow + RefusedBackoff;
            Problem($"The DeepSkyLog server at {DeepSkyLogServer.BaseUrl} doesn't support Target Scheduler yet "
                    + "(it answered with a web page); will try again in an hour", warning: true);
        }

        private async Task<TsCommandList> FetchCommandsAsync(string profileId, string token) {
            string url = $"{DeepSkyLogServer.BaseUrl}/api/v1/nina/target-scheduler/commands?profileId="
                         + Uri.EscapeDataString(profileId);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            try {
                using HttpResponseMessage response = await client.SendAsync(request);
                if (response.IsSuccessStatusCode) {
                    string body = await response.Content.ReadAsStringAsync();
                    if (!ServerReply.IsApiJson(response.Content.Headers.ContentType?.MediaType, body)) {
                        NotDeepSkyLog();
                        return null;
                    }
                    try {
                        return JsonConvert.DeserializeObject<TsCommandList>(body);
                    } catch (JsonException ex) {
                        Problem($"DeepSkyLog sent Target Scheduler changes this plugin can't read: {ex.Message}", warning: true);
                        return null;
                    }
                }
                if (DeepSkyLogWatcher.Classify(response.StatusCode) != UploadResult.Transient) {
                    pausedUntilUtc = DateTime.UtcNow + RefusedBackoff;
                }
                Problem($"DeepSkyLog Target Scheduler changes not available ({(int)response.StatusCode})", warning: false);
            } catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException) {
                Problem($"DeepSkyLog could not check for Target Scheduler changes: {ex.Message}", warning: false);
            }
            return null;
        }

        private static async Task ReportResultAsync(long commandId, TsWriteResult result, string token) {
            string url = $"{DeepSkyLogServer.BaseUrl}/api/v1/nina/target-scheduler/commands/{commandId}/result";
            string json = JsonConvert.SerializeObject(new TsCommandResult { Success = result.Success, Message = result.Message });
            using var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            try {
                using HttpResponseMessage response = await client.SendAsync(request);
                if (!response.IsSuccessStatusCode) {
                    Logger.Warning($"DeepSkyLog did not take the result of Target Scheduler change {commandId} "
                                   + $"({(int)response.StatusCode}); it will be offered again and re-applied safely");
                }
            } catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException) {
                Logger.Warning($"Could not report Target Scheduler change {commandId} to DeepSkyLog: {ex.Message}");
            }
        }

        private void Problem(string message, bool warning) {
            if (message == lastProblem) return;
            lastProblem = message;
            if (warning) Logger.Warning(message); else Logger.Info(message);
        }

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (profileService != null) {
                profileService.ProfileChanged -= OnProfileChanged;
            }
            timer?.Dispose();
            timer = null;
            commandTimer?.Dispose();
            commandTimer = null;
            // gate is not disposed: a sync may still be in flight and would throw on Release().
            GC.SuppressFinalize(this);
        }
    }
}
