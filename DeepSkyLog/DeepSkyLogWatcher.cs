using DeepSkyLog.NINAPlugin.Properties;
using Namotion.Reflection;
using Newtonsoft.Json;
using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static NINA.Equipment.Model.CaptureSequence;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// How the server answered an upload, and therefore what to do with the payload.
    /// </summary>
    public enum UploadResult {
        /// <summary>Stored (or already known). Drop the local copy.</summary>
        Success,

        /// <summary>Network error, timeout, throttling or a server fault. Worth retrying as-is.</summary>
        Transient,

        /// <summary>
        /// The server rejected the payload or the account — a stale equipment/location, an
        /// expired subscription, a malformed body. Re-sending the identical request can only fail
        /// again, so it must not go back on the retry queue.
        /// </summary>
        Rejected,

        /// <summary>
        /// The endpoint or the credentials are the problem, not the payload: the route does not
        /// exist on this server (404) or the token is no longer accepted (401).
        ///
        /// <para>Kept distinct from <see cref="Rejected"/> because the data is perfectly good and
        /// will upload once the deploy lands or the user signs in again. Treating these as
        /// "delivered" is how telemetry silently discarded every batch while reporting success.</para>
        /// </summary>
        Unavailable
    }

    /// <summary>Why frames cannot be delivered until the user signs in (again).</summary>
    public enum SignInProblem {
        /// <summary>The plugin is enabled but no DeepSkyLog account is connected.</summary>
        NotSignedIn,

        /// <summary>The server answered 401: the stored token is no longer accepted.</summary>
        TokenRejected
    }

    public class DeepSkyLogWatcher {
        // 30s to match the telemetry uploader; the default 100s let a black-holed connection stall
        // a retry pass for most of two minutes.
        private static readonly HttpClient client =
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) }.WithIdentity();
        private static readonly string TempFolderPath = Path.GetTempPath();
        private static readonly ConcurrentQueue<string> retryQueue = new ();
        private static readonly SemaphoreSlim retrySemaphore = new(1, 1);

        private const string PendingPrefix = "dsl_request_";
        private const string RejectedPrefix = "dsl_rejected_";

        /// <summary>
        /// Ceiling on how many queued payloads one retry pass will attempt. A pass runs per saved
        /// frame, so without a cap a long backlog turns every exposure into a burst of requests.
        /// </summary>
        private const int MaxRetriesPerPass = 50;

        /// <summary>
        /// A retry pass runs once per saved frame. That is harmless when the server is up, but with
        /// the link down it means every exposure fires another <see cref="MaxRetriesPerPass"/>
        /// doomed requests — a night of imaging becomes tens of thousands of failed calls from one
        /// rig alone. After a failing pass the next one is pushed out exponentially instead.
        /// </summary>
        private const int RetryBackoffBaseSeconds = 60;
        private const int RetryBackoffMaxSeconds = 1800;

        /// <summary>
        /// Pending payloads are dropped once they are this old. A rig that is offline for weeks
        /// should not accumulate an unbounded spool that it then dumps on the server all at once.
        /// </summary>
        private const int PendingMaxAgeDays = 14;

        private static readonly Random retryJitter = new();
        private static DateTime nextRetryAllowedUtc = DateTime.MinValue;
        private static int consecutiveRetryFailures;

        public DeepSkyLogWatcher(IImageSaveMediator imageSaveMediator) {
            imageSaveMediator.ImageSaved += ImageSaveMeditator_ImageSaved;
            Logger.Debug("DeepSkyLog is loading");
        }

        private void ImageSaveMeditator_ImageSaved(object sender, ImageSavedEventArgs msg) {
            if (!Settings.Default.DeepSkyLogEnabled) {
                Logger.Debug("DeepSkyLog not enabled");
                return;
            }
            Logger.Debug("DeepSkyLog is enabled");

            string imageType = msg?.MetaData?.Image?.ImageType;
            if (!UploadLogic.ShouldUploadImageType(imageType,
                                                   Settings.Default.DeepSkyLogAllowSnapshots,
                                                   Settings.Default.DeepSkyLogSkipCalibrationFrames)) {
                Logger.Debug($"DeepSkyLog is not uploading this {imageType ?? "untyped"} frame; " +
                            "only light frames are sent unless the plugin options say otherwise");
                return;
            }

            try {
                Task.Run(() => ProcessImageSave(msg));
            } catch (Exception e) {
                Logger.Warning($"session metadata save failed: {e.Message}");
            }
        }

        private async Task ProcessImageSave(ImageSavedEventArgs msg) {
            try {
                // Attempt to retry any failed requests first
                await RetryFailedRequestsAsync();

                string imageFilePath = UploadLogic.GetImageFilePath(msg.PathToImage);
                WeatherMetaDataRecord weatherRecord = new WeatherMetaDataRecord(msg);
                ImageMetaDataRecord imageMetaDataRecord = new ImageMetaDataRecord(msg, imageFilePath);
                AcquisitionMetaDataRecord acquisitionMetaDataRecord = new AcquisitionMetaDataRecord(msg);

                // Calculate checksum of the first 50KB of the image file
                string checksum = UploadLogic.CalculateFileChecksum(imageFilePath);
                if (string.IsNullOrEmpty(checksum)) {
                    // File was unreadable or not yet flushed. Fall back to a deterministic key from
                    // the path and exposure start so the frame still uploads and de-duplicates on
                    // re-send — the server rejects a null checksum and drops the whole frame.
                    checksum = UploadLogic.FallbackChecksum(imageFilePath, msg.MetaData.Image.ExposureStart);
                    Logger.Debug($"No file checksum for {imageFilePath}; using fallback {checksum}");
                }

                var combinedData = new {
                    weatherRecord,
                    imageMetaDataRecord,
                    acquisitionMetaDataRecord,
                    Checksum = checksum
                };

                // Serialize to JSON
                string json = JsonConvert.SerializeObject(combinedData);
                string tempFilePath = GetTempFilePath(msg.MetaData.Image.ExposureStart);
                Logger.Debug($"Saved DSL file to {tempFilePath}");

                // Get selected location and equipment IDs
                var (locationId, equipmentId) = GetSelectedIds();
                Logger.Debug($"Using location ID: {locationId}, equipment ID: {equipmentId}");

                // Nobody signed in: posting would only earn a 401. Keep the frame so it uploads
                // after sign-in, and tell the user why nothing is arriving.
                if (string.IsNullOrEmpty(TokenStorage.Load())) {
                    SaveFailedRequest(tempFilePath, json);
                    RaiseSignInRequired(SignInProblem.NotSignedIn);
                    return;
                }

                // Try posting the data with location and equipment parameters
                switch (await TryPostToServerAsync(json, locationId, equipmentId)) {
                    case UploadResult.Transient:
                    case UploadResult.Unavailable:
                        // Good payload, unreachable or unauthenticated server. Spool it: a deploy
                        // or a fresh sign-in makes it uploadable without the user doing anything.
                        SaveFailedRequest(tempFilePath, json);
                        break;

                    case UploadResult.Rejected:
                        QuarantineRequest(tempFilePath, json);
                        break;
                }
            } catch (Exception ex) {
                Logger.Debug($"Unexpected error in ProcessImageSave: {ex.Message}");
            }
        }

        /// <summary>
        /// Decide whether a failed status code is worth retrying.
        ///
        /// <para>Everything used to be retried forever, which turned a permanent rejection — a
        /// deleted equipment, a lapsed subscription — into an unbounded loop: one more queued file
        /// per captured frame, with the whole queue replayed on every subsequent frame.</para>
        /// </summary>
        internal static UploadResult Classify(System.Net.HttpStatusCode status) {
            int code = (int)status;

            // Throttling and timeouts are 4xx but explicitly mean "try again later".
            if (status == System.Net.HttpStatusCode.RequestTimeout ||
                code == 429) {
                return UploadResult.Transient;
            }

            // Server-side faults: the payload is fine, the far end is not.
            if (code >= 500) {
                return UploadResult.Transient;
            }

            // Not the payload's fault: the route is missing on this server, or the token has
            // stopped being accepted. Both fix themselves without the caller changing anything.
            if (code == 401 || code == 404) {
                return UploadResult.Unavailable;
            }

            // 426: this plugin build is below the version the server will accept. Retrying cannot
            // help, but the frames are perfectly good — quarantining them means the user can replay
            // the queue from the options page once they have updated, rather than losing the night.
            if (code == 426) {
                return UploadResult.Rejected;
            }

            // Any other 4xx is about this request and will not fix itself.
            if (code >= 400) {
                return UploadResult.Rejected;
            }

            return UploadResult.Transient;
        }

        /// <summary>
        /// Raised when the server refuses an upload outright — most often a location or equipment
        /// that no longer exists in the account. Until now that verdict lived only in the log; this
        /// lets the options page and a NINA notification put it in front of the user, whose action
        /// (re-selecting in the options) is the only thing that can fix it.
        /// </summary>
        /// <remarks>Arguments are the server's error code (null when the body is not our
        /// envelope) and its human-readable message.</remarks>
        public static event Action<string, string> UploadRejected;

        /// <summary>
        /// Raised when frames cannot be delivered for want of a (valid) sign-in. Until now a 401 was
        /// only logged, so a token that expired mid-night left the options page saying "Connected"
        /// while every frame was being spooled. The subscriber throttles the notification.
        /// </summary>
        public static event Action<SignInProblem> SignInRequired;

        /// <summary>Raised on a delivered upload, so a stale-selection warning can clear itself.</summary>
        public static event Action UploadSucceeded;

        /// <summary>How many rejected payloads are parked on disk waiting for the user to retry.</summary>
        public static int CountParkedUploads() {
            try {
                return Directory.GetFiles(TempFolderPath, RejectedPrefix + "*.json").Length;
            } catch (Exception) {
                return 0;
            }
        }

        /// <summary>
        /// User-initiated replay of the parked uploads. Deliberately the only path that requeues
        /// them: replaying as a side effect of a dropdown change meant one mis-click shipped the
        /// whole backlog to the wrong equipment before the user could correct it. An explicit
        /// action also resets the retry cooldown — the user just asked, so answer now — and works
        /// with no session running, when there is no frame save to piggyback on.
        /// </summary>
        public static async Task RetryParkedUploadsAsync() {
            RequeueRejectedRequests();
            nextRetryAllowedUtc = DateTime.MinValue;
            consecutiveRetryFailures = 0;
            await RetryFailedRequestsAsync();
        }

        private static void RaiseUploadOutcome(string rejectionMessage, string errorCode = null) {
            // Subscriber faults must not surface into the upload path.
            try {
                if (rejectionMessage == null) {
                    UploadSucceeded?.Invoke();
                } else {
                    UploadRejected?.Invoke(errorCode, rejectionMessage);
                }
            } catch (Exception ex) {
                Logger.Debug($"DeepSkyLog upload-outcome notification failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Raised when a good frame could not be delivered because of the server or the network
        /// (not the sign-in, which has its own event), with a short reason. The subscriber decides
        /// when an outage has lasted long enough to tell the user.
        /// </summary>
        public static event Action<string> UploadStalled;

        internal const string NotDeepSkyLogReason = "the server address answers with a web page, not DeepSkyLog";

        /// <summary>Frames waiting on this PC for the server, not counting parked rejections.</summary>
        public static int CountPendingUploads() {
            try {
                return Directory.GetFiles(TempFolderPath, PendingPrefix + "*.json").Length;
            } catch (Exception) {
                return 0;
            }
        }

        private static void RaiseUploadStalled(string reason) {
            try {
                UploadStalled?.Invoke(reason);
            } catch (Exception ex) {
                Logger.Debug($"DeepSkyLog upload-stalled notification failed: {ex.Message}");
            }
        }

        /// <summary>Shared with the telemetry uploader, whose 401s mean the same thing.</summary>
        internal static void RaiseSignInRequired(SignInProblem problem) {
            try {
                SignInRequired?.Invoke(problem);
            } catch (Exception ex) {
                Logger.Debug($"DeepSkyLog sign-in notification failed: {ex.Message}");
            }
        }

        /// <summary>The server's code for "this account's plan does not include the NINA plugin".</summary>
        internal static bool IsSubscriptionRequired(string errorCode) {
            return string.Equals(errorCode, "SUBSCRIPTION_REQUIRED", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<UploadResult> TryPostToServerAsync(string json, string locationId = null, string equipmentId = null) {
            try {
                Logger.Debug($"Preparing server request: {json}");

                // Build query parameters
                var queryParams = new List<string>();
                if (!string.IsNullOrEmpty(locationId))
                    queryParams.Add($"location={Uri.EscapeDataString(locationId)}");
                if (!string.IsNullOrEmpty(equipmentId))
                    queryParams.Add($"equipment={Uri.EscapeDataString(equipmentId)}");
                Logger.Debug($"Request Query Params: location={locationId} equipment={equipmentId}");
                var queryString = queryParams.Count > 0 ? "?" + string.Join("&", queryParams) : "";
                var baseUrl = $"{DeepSkyLogServer.BaseUrl}/api/v1/nina/upload";
                var fullUrl = $"{baseUrl}{queryString}";

                using var request = new HttpRequestMessage(HttpMethod.Post, fullUrl) {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TokenStorage.Load());

                using var response = await client.SendAsync(request);
                Logger.Debug($"Server response: {response.StatusCode}");

                string responseContent = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode) {
                    // A 200 with an HTML page is not DeepSkyLog storing the frame: deleting the
                    // local copy on it would lose the frame. Keep it and retry.
                    if (!ServerReply.IsApiJson(response.Content.Headers.ContentType?.MediaType, responseContent)) {
                        Logger.Error($"DeepSkyLog upload got a web page instead of a DeepSkyLog reply from {DeepSkyLogServer.BaseUrl}; "
                                     + "check the server address. The frame is kept on this PC and will be sent again.");
                        RaiseUploadStalled(NotDeepSkyLogReason);
                        return UploadResult.Transient;
                    }
                    RaiseUploadOutcome(null);
                    return UploadResult.Success;
                }
                UploadResult result = Classify(response.StatusCode);

                if (result == UploadResult.Rejected) {
                    // Surfaced at Error, not Debug: this is the only place the user is told what
                    // to actually do (e.g. "Re-select your equipment and location in the plugin
                    // settings"), and Debug logging is off for most people.
                    Logger.Error($"DeepSkyLog rejected the upload ({(int)response.StatusCode} {response.StatusCode}): {DescribeError(responseContent)}");
                    RaiseUploadOutcome(DescribeError(responseContent), ErrorCode(responseContent));
                } else if (result == UploadResult.Unavailable) {
                    Logger.Error($"DeepSkyLog is not accepting uploads ({(int)response.StatusCode} {response.StatusCode}): {DescribeError(responseContent)}. "
                                 + "Frames are being kept locally and will upload once this clears — sign in again if it persists.");
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) {
                        RaiseSignInRequired(SignInProblem.TokenRejected);
                    } else {
                        RaiseUploadStalled($"the server has no upload address here ({(int)response.StatusCode})");
                    }
                } else {
                    Logger.Warning($"DeepSkyLog upload failed, will retry ({(int)response.StatusCode} {response.StatusCode}): {DescribeError(responseContent)}");
                    RaiseUploadStalled($"the server answered {(int)response.StatusCode}");
                }
                return result;
            } catch (Exception ex) {
                Logger.Warning($"Error posting data, will retry: {ex.Message}");
                RaiseUploadStalled(ex is TaskCanceledException ? "the server did not answer in time" : "it can't be reached");
            }
            return UploadResult.Transient;
        }

        /// <summary>Pull the human-readable message out of the API error envelope, if there is one.</summary>
        internal static string DescribeError(string responseContent) {
            try {
                // Only the human Message is shown; the error code (STALE_LOCATION_REFERENCE, ...)
                // is for logs and support, not for the user to read.
                var error = JsonConvert.DeserializeObject<ApiErrorResponse>(responseContent);
                if (!string.IsNullOrWhiteSpace(error?.Message)) {
                    return error.Message;
                }
                if (!string.IsNullOrWhiteSpace(error?.Error)) {
                    return error.Error;
                }
            } catch (Exception) {
                // Not our envelope; fall through to the raw body.
            }
            return string.IsNullOrWhiteSpace(responseContent) ? "(no response body)" : responseContent;
        }

        /// <summary>
        /// The machine-readable code out of the API error envelope ("SUBSCRIPTION_REQUIRED",
        /// "STALE_LOCATION_REFERENCE", ...), or null when the body is not our envelope. Callers use
        /// it to tell a refusal they can act on from one they can only report.
        /// </summary>
        internal static string ErrorCode(string responseContent) {
            try {
                var error = JsonConvert.DeserializeObject<ApiErrorResponse>(responseContent);
                return string.IsNullOrWhiteSpace(error?.Error) ? null : error.Error;
            } catch (Exception) {
                return null;
            }
        }

        private static void SaveFailedRequest(string filePath, string json) {
            try {
                File.WriteAllText(filePath, json);
                retryQueue.Enqueue(filePath);
                Logger.Debug($"Failed request saved to {filePath} for retry.");
            } catch (Exception ex) {
                Logger.Warning($"Error saving failed request: {ex.Message}");
            }
        }

        /// <summary>
        /// Park a rejected payload under a name the retry scan ignores.
        ///
        /// <para>Kept on disk rather than deleted: the usual cause is a fixable misconfiguration,
        /// and <see cref="RetryParkedUploadsAsync"/> puts these back in the queue when the user
        /// clicks the retry button in the options after fixing their selection.</para>
        /// </summary>
        private static void QuarantineRequest(string filePath, string json) {
            try {
                string rejectedPath = ToRejectedPath(filePath);
                File.WriteAllText(rejectedPath, json);
                if (!string.Equals(rejectedPath, filePath, StringComparison.OrdinalIgnoreCase) && File.Exists(filePath)) {
                    File.Delete(filePath);
                }
                Logger.Warning($"Upload parked at {rejectedPath}; it will be retried if you change your DeepSkyLog location or equipment.");
            } catch (Exception ex) {
                Logger.Warning($"Error parking rejected request: {ex.Message}");
            }
        }

        private static string ToRejectedPath(string pendingPath) {
            string name = Path.GetFileName(pendingPath);
            if (name.StartsWith(PendingPrefix, StringComparison.OrdinalIgnoreCase)) {
                name = RejectedPrefix + name.Substring(PendingPrefix.Length);
            }
            return Path.Combine(TempFolderPath, name);
        }

        /// <summary>
        /// Move parked payloads back onto the retry queue. Called when the user picks a different
        /// location or equipment — the most likely fix for whatever the server objected to.
        /// </summary>
        public static void RequeueRejectedRequests() {
            try {
                int restored = 0;
                foreach (string rejectedPath in Directory.GetFiles(TempFolderPath, RejectedPrefix + "*.json")) {
                    string name = Path.GetFileName(rejectedPath);
                    string pendingPath = Path.Combine(TempFolderPath, PendingPrefix + name.Substring(RejectedPrefix.Length));
                    File.Move(rejectedPath, pendingPath, true);
                    restored++;
                }

                if (restored > 0) {
                    Logger.Info($"DeepSkyLog: re-queued {restored} previously rejected upload(s) after a settings change.");
                }
            } catch (Exception ex) {
                Logger.Warning($"Error re-queueing rejected requests: {ex.Message}");
            }
        }

        private static async Task RetryFailedRequestsAsync() {
            if (!retrySemaphore.Wait(0)) {
                return; // Avoid concurrent retries
            }

            try {
                if (DateTime.UtcNow < nextRetryAllowedUtc) {
                    return; // Still cooling down from a failed pass.
                }

                // Without a token every retry is a 401. The files stay put and go out after
                // sign-in; this is not a failed pass, so it does not feed the backoff.
                if (string.IsNullOrEmpty(TokenStorage.Load())) {
                    RaiseSignInRequired(SignInProblem.NotSignedIn);
                    return;
                }

                // Rebuild from disk each pass. The per-pass cap means entries can be left over,
                // and the scan re-adds every file, so without this the queue grows without bound.
                while (retryQueue.TryDequeue(out _)) { }

                foreach (string filePath in Directory.GetFiles(TempFolderPath, PendingPrefix + "*.json")) {
                    if (TryExpirePending(filePath)) {
                        continue;
                    }
                    retryQueue.Enqueue(filePath);
                }

                // Get current selected location and equipment IDs for retries
                var (locationId, equipmentId) = GetSelectedIds();

                int attempted = 0;
                int rejected = 0;
                bool transientFailure = false;

                while (attempted < MaxRetriesPerPass && retryQueue.TryDequeue(out string filePath)) {
                    if (!File.Exists(filePath)) {
                        continue; // Already handled by an earlier pass.
                    }

                    string json = File.ReadAllText(filePath);
                    attempted++;

                    switch (await TryPostToServerAsync(json, locationId, equipmentId)) {
                        case UploadResult.Success:
                            File.Delete(filePath);
                            Logger.Debug($"Retried request successfully sent and removed {filePath}.");
                            break;

                        case UploadResult.Rejected:
                            // Park it so the next frame does not replay the same doomed request.
                            QuarantineRequest(filePath, json);
                            rejected++;
                            break;

                        case UploadResult.Unavailable:
                            // Leave it pending — the payload is fine and the server will take it
                            // once it is back. Backs off on the same curve as a transient failure.
                            transientFailure = true;
                            break;

                        case UploadResult.Transient:
                            // Leave the file in place; the next pass picks it up again. Stop here
                            // rather than working through the backlog: the link is down, and the
                            // remaining files would just be another 49 failed requests.
                            transientFailure = true;
                            break;
                    }

                    if (transientFailure) {
                        break;
                    }
                }

                UpdateRetryBackoff(transientFailure);

                if (rejected > 0) {
                    Logger.Error($"DeepSkyLog: {rejected} upload(s) were rejected and are not being retried. Check your location and equipment selection in the plugin options.");
                }
            } catch (Exception ex) {
                Logger.Warning($"Error during retry process: {ex.Message}");
            } finally {
                retrySemaphore.Release();
            }
        }

        /// <summary>
        /// Pushes the next retry pass out after a failed one, and pulls it back in as soon as a pass
        /// gets through. Jittered so rigs that all lost the same server do not return in lockstep.
        /// </summary>
        private static void UpdateRetryBackoff(bool transientFailure) {
            if (!transientFailure) {
                consecutiveRetryFailures = 0;
                nextRetryAllowedUtc = DateTime.MinValue;
                return;
            }

            consecutiveRetryFailures++;
            int backoff = Math.Min(RetryBackoffBaseSeconds * (1 << Math.Min(consecutiveRetryFailures - 1, 5)),
                                   RetryBackoffMaxSeconds);
            backoff += retryJitter.Next(0, Math.Max(1, backoff / 4));
            nextRetryAllowedUtc = DateTime.UtcNow.AddSeconds(backoff);
            Logger.Debug($"DeepSkyLog retry pass backing off for {backoff}s");
        }

        /// <summary>Deletes a pending payload that is too old to be worth sending. </summary>
        private static bool TryExpirePending(string filePath) {
            try {
                if (File.GetLastWriteTimeUtc(filePath) >= DateTime.UtcNow.AddDays(-PendingMaxAgeDays)) {
                    return false;
                }
                File.Delete(filePath);
                Logger.Warning($"DeepSkyLog dropped a pending upload older than {PendingMaxAgeDays} days: {filePath}");
                return true;
            } catch (Exception ex) {
                Logger.Debug($"Could not expire pending upload {filePath}: {ex.Message}");
                return false;
            }
        }

        private static string GetTempFilePath(DateTime exposureStart) {
            string fileName = $"dsl_request_{exposureStart:yyyyMMdd_HHmmss}.json";
            return Path.Combine(TempFolderPath, fileName);
        }

        /// <summary>
        /// The account's locations, or null when they could not be fetched. Null rather than an
        /// empty list: an empty list reads as "the account has none", which made every network
        /// blip report the saved selection as deleted and blank the dropdowns.
        /// </summary>
        public static async Task<List<Location>> GetLocationsAsync(string apiKey) {
            try {
                string baseUrl = DeepSkyLogServer.BaseUrl;
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/list/locations");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

                using var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();

                Logger.Debug($"Locations API response: {response.StatusCode}");

                if (response.IsSuccessStatusCode) {
                    var locationResponse = JsonConvert.DeserializeObject<LocationListResponse>(responseContent);
                    if (locationResponse?.Success == true) {
                        return locationResponse.Locations ?? new List<Location>();
                    }
                    Logger.Warning("Failed to fetch locations: the server did not report success");
                } else {
                    var errorResponse = JsonConvert.DeserializeObject<ApiErrorResponse>(responseContent);
                    Logger.Warning($"Failed to fetch locations: {errorResponse?.Message ?? response.StatusCode.ToString()}");
                }
            } catch (Exception ex) {
                Logger.Warning($"Error fetching locations: {ex.Message}");
            }
            return null;
        }

        /// <summary>The account's equipment, or null when it could not be fetched. See <see cref="GetLocationsAsync"/>.</summary>
        public static async Task<List<Equipment>> GetEquipmentsAsync(string apiKey) {
            try {
                string baseUrl = DeepSkyLogServer.BaseUrl;
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v1/list/equipments");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

                using var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();

                Logger.Debug($"Equipment API response: {response.StatusCode}");

                if (response.IsSuccessStatusCode) {
                    var equipmentResponse = JsonConvert.DeserializeObject<EquipmentListResponse>(responseContent);
                    if (equipmentResponse?.Success == true) {
                        return equipmentResponse.Equipments ?? new List<Equipment>();
                    }
                    Logger.Warning("Failed to fetch equipment: the server did not report success");
                } else {
                    var errorResponse = JsonConvert.DeserializeObject<ApiErrorResponse>(responseContent);
                    Logger.Warning($"Failed to fetch equipment: {errorResponse?.Message ?? response.StatusCode.ToString()}");
                }
            } catch (Exception ex) {
                Logger.Warning($"Error fetching equipment: {ex.Message}");
            }
            return null;
        }

        private static (string locationId, string equipmentId) GetSelectedIds() {
            string locationId = null;
            string equipmentId = null;

            if (Settings.Default.SelectedLocationId > 0) {
                locationId = Settings.Default.SelectedLocationId.ToString();
                Logger.Debug($"Using location ID: {locationId}");
            }

            if (Settings.Default.SelectedEquipmentId > 0) {
                equipmentId = Settings.Default.SelectedEquipmentId.ToString();
                Logger.Debug($"Using equipment ID: {equipmentId}");
            }

            Logger.Debug($"GetSelectedIds returning: location='{locationId}', equipment='{equipmentId}'");
            return (locationId, equipmentId);
        }

        /// <summary>
        /// Check the saved location/equipment IDs against what the account actually has.
        ///
        /// <para>The options dropdowns resolve the saved ID against the fetched list, so a deleted
        /// entry simply renders blank — but uploads keep sending the saved ID, because that is read
        /// straight from settings. The result is a selector that looks merely unset while every
        /// frame is being rejected. This turns that into an explicit message.</para>
        /// </summary>
        /// <returns>A warning to show the user, or null when both selections resolve.</returns>
        public static string ValidateSelectedIds(List<Location> locations, List<Equipment> equipments) {
            var problems = new List<string>();

            int locationId = Settings.Default.SelectedLocationId;
            if (locationId > 0 && locations != null && !locations.Any(l => l.Id == locationId)) {
                problems.Add($"location {locationId}");
            }

            int equipmentId = Settings.Default.SelectedEquipmentId;
            if (equipmentId > 0 && equipments != null && !equipments.Any(e => e.Id == equipmentId)) {
                problems.Add($"equipment {equipmentId}");
            }

            if (problems.Count == 0) {
                return null;
            }

            bool both = problems.Count > 1;
            string warning = $"Your saved {string.Join(" and ", problems)} no longer {(both ? "exist" : "exists")} " +
                             $"in your DeepSkyLog account. Pick {(both ? "them" : "it")} again in the plugin options. " +
                             "Until then, frames the server refuses are kept on this PC.";
            Logger.Error($"DeepSkyLog: {warning}");
            return warning;
        }

        public class ImageMetaDataRecord {
            public int ExposureNumber { get; set; }
            public string FilePath { get; set; }
            public string FilterName { get; set; }
            public string ExposureStart { get; set; }
            public double Duration { get; set; }
            public string Binning { get; set; }
            public double CameraTemp { get; set; }
            public double CameraTargetTemp { get; set; }
            public int Gain { get; set; }
            public int Offset { get; set; }
            public double ADUStDev { get; set; }
            public double ADUMean { get; set; }
            public double ADUMedian { get; set; }
            public int ADUMin { get; set; }
            public int ADUMax { get; set; }
            public int DetectedStars { get; set; }
            public double HFR { get; set; }
            public double HFRStDev { get; set; }
            public double FWHM { get; set; }
            public double Eccentricity { get; set; }
            public double GuidingRMS { get; set; }
            public double GuidingRMSArcSec { get; set; }
            public double GuidingRMSRA { get; set; }
            public double GuidingRMSRAArcSec { get; set; }
            public double GuidingRMSDEC { get; set; }
            public double GuidingRMSDECArcSec { get; set; }
            public double GuidingPeakRAArcSec { get; set; }
            public double GuidingPeakDECArcSec { get; set; }
            public int GuideStepCount { get; set; }
            public int? FocuserPosition { get; set; }
            public double FocuserTemp { get; set; }
            public double RotatorPosition { get; set; }
            public string PierSide { get; set; }
            public double Airmass { get; set; }
            public string ExposureStartUTC { get; set; }
            public double MountRA { get; set; }
            public double MountDec { get; set; }

            public ImageMetaDataRecord() {
            }

            public ImageMetaDataRecord(ImageSavedEventArgs msg, string ImageFilePath) {
                ExposureNumber = msg.MetaData.Image.ExposureNumber;
                FilePath = ImageFilePath;
                FilterName = msg.Filter;
                ExposureStart = Utility.Utility.FormatDateTime(msg.MetaData.Image.ExposureStart);
                ExposureStartUTC = Utility.Utility.FormatDateTimeISO8601(msg.MetaData.Image.ExposureStart);
                Duration = Utility.Utility.ReformatDouble(msg.Duration);
                Binning = msg.MetaData.Image.Binning?.ToString();

                CameraTemp = Utility.Utility.ReformatDouble(msg.MetaData.Camera.Temperature);
                CameraTargetTemp = Utility.Utility.ReformatDouble(msg.MetaData.Camera.SetPoint);

                Gain = msg.MetaData.Camera.Gain;
                Offset = msg.MetaData.Camera.Offset;

                ADUStDev = Utility.Utility.ReformatDouble(msg.Statistics.StDev);
                ADUMean = Utility.Utility.ReformatDouble(msg.Statistics.Mean);
                ADUMedian = Utility.Utility.ReformatDouble(msg.Statistics.Median);
                ADUMin = msg.Statistics.Min;
                ADUMax = msg.Statistics.Max;

                DetectedStars = msg.StarDetectionAnalysis.DetectedStars;
                HFR = Utility.Utility.ReformatDouble(msg.StarDetectionAnalysis.HFR);
                HFRStDev = Utility.Utility.ReformatDouble(msg.StarDetectionAnalysis.HFRStDev);

                FWHM = GetHocusFocusMetric(msg.StarDetectionAnalysis, "FWHM");
                Eccentricity = GetHocusFocusMetric(msg.StarDetectionAnalysis, "Eccentricity");

                GuidingRMS = GetGuidingMetric(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.Total);
                GuidingRMSArcSec = GetGuidingMetricArcSec(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.Total);
                GuidingRMSRA = GetGuidingMetric(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.RA);
                GuidingRMSRAArcSec = GetGuidingMetricArcSec(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.RA);
                GuidingRMSDEC = GetGuidingMetric(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.Dec);
                GuidingRMSDECArcSec = GetGuidingMetricArcSec(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.Dec);
                // The worst single guide step of the exposure, not its average. An RMS survives one
                // jump big enough to smear the stars; this is what catches it. NINA tracks it
                // alongside the RMS, so it is already sitting here.
                GuidingPeakRAArcSec = GetGuidingMetricArcSec(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.PeakRA);
                GuidingPeakDECArcSec = GetGuidingMetricArcSec(msg.MetaData.Image, msg.MetaData.Image?.RecordedRMS?.PeakDec);
                GuideStepCount = msg.MetaData.Image?.RecordedRMS?.DataPoints ?? 0;

                FocuserPosition = msg.MetaData.Focuser.Position;
                FocuserTemp = Utility.Utility.ReformatDouble(msg.MetaData.Focuser.Temperature);
                RotatorPosition = Utility.Utility.ReformatDouble(msg.MetaData.Rotator.Position);
                PierSide = GetPierSide(msg.MetaData.Telescope.SideOfPier);

                Airmass = Utility.Utility.ReformatDouble(msg.MetaData.Telescope.Airmass);

                MountRA = msg.MetaData.Telescope.Coordinates.RADegrees;
                MountDec = msg.MetaData.Telescope.Coordinates.Dec;
            }

            private double GetHocusFocusMetric(IStarDetectionAnalysis starDetectionAnalysis, string propertyName) {
                return starDetectionAnalysis.HasProperty(propertyName) ?
                    (Double)starDetectionAnalysis.GetType().GetProperty(propertyName).GetValue(starDetectionAnalysis) :
                    Double.NaN;
            }

            private double GetGuidingMetric(ImageParameter image, double? metric) {
                return (image.RecordedRMS != null && metric != null) ? Utility.Utility.ReformatDouble((double)metric) : 0.0;
            }

            private double GetGuidingMetricArcSec(ImageParameter image, double? metric) {
                return (image.RecordedRMS != null && metric != null) ? Utility.Utility.ReformatDouble((double)(metric * image.RecordedRMS.Scale)) : 0.0;
            }

            private string GetPierSide(PierSide sideOfPier) {
                switch (sideOfPier) {
                    case NINA.Core.Enum.PierSide.pierEast: return "East";
                    case NINA.Core.Enum.PierSide.pierWest: return "West";
                    default: return "n/a";
                }
            }
        }
        public class WeatherMetaDataRecord {
            public int ExposureNumber { get; set; }
            public string ExposureStart { get; set; }
            public double Temperature { get; set; }
            public double DewPoint { get; set; }
            public double Humidity { get; set; }
            public double Pressure { get; set; }
            public double WindSpeed { get; set; }
            public double WindDirection { get; set; }
            public double WindGust { get; set; }
            public double CloudCover { get; set; }
            public double SkyTemperature { get; set; }
            public double SkyBrightness { get; set; }
            public double SkyQuality { get; set; }
            public string ExposureStartUTC { get; set; }

            public WeatherMetaDataRecord() {
            }

            public WeatherMetaDataRecord(ImageSavedEventArgs msg) {
                ExposureNumber = msg.MetaData.Image.ExposureNumber;
                ExposureStart = Utility.Utility.FormatDateTime(msg.MetaData.Image.ExposureStart);
                ExposureStartUTC = Utility.Utility.FormatDateTimeISO8601(msg.MetaData.Image.ExposureStart);
                WeatherDataParameter weatherData = msg.MetaData.WeatherData;
                Temperature = SafeRound(weatherData.Temperature, 1);
                DewPoint = SafeRound(weatherData.DewPoint, 1);
                Humidity = weatherData.Humidity;
                Pressure = weatherData.Pressure;
                WindSpeed = weatherData.WindSpeed;
                WindDirection = weatherData.WindDirection;
                WindGust = weatherData.WindGust;
                CloudCover = weatherData.CloudCover;
                SkyTemperature = SafeRound(weatherData.SkyTemperature, 1);
                SkyBrightness = weatherData.SkyBrightness;
                SkyQuality = weatherData.SkyQuality;
            }

            private double SafeRound(double value, int digits) {
                return (Double.IsNaN(value)) ? value : Math.Round(value, digits);
            }
        }

        public class AcquisitionMetaDataRecord {
            public string TargetName { get; }
            public string RACoordinates { get; }
            public string DECCoordinates { get; }
            public string TelescopeName { get; }
            public double FocalLength { get; }
            public double FocalRatio { get; }
            public string CameraName { get; }
            public double PixelSize { get; }
            public int BitDepth { get; }
            public double ObserverLatitude { get; }
            public double ObserverLongitude { get; }
            public double ObserverElevation { get; }

            public AcquisitionMetaDataRecord() { }

            public AcquisitionMetaDataRecord(ImageSavedEventArgs msg) {
                TargetName = msg.MetaData.Target.Name;
                RACoordinates = UploadLogic.ReformatRA(msg.MetaData.Target.Coordinates?.RAString);
                DECCoordinates = UploadLogic.ReformatDEC(msg.MetaData.Target.Coordinates?.DecString);
                TelescopeName = msg.MetaData.Telescope.Name;
                FocalLength = Utility.Utility.ReformatDouble(msg.MetaData.Telescope.FocalLength);
                FocalRatio = Utility.Utility.ReformatDouble(msg.MetaData.Telescope.FocalRatio);
                CameraName = msg.MetaData.Camera.Name;
                PixelSize = Utility.Utility.ReformatDouble(msg.MetaData.Camera.PixelSize);
                BitDepth = msg.Statistics.BitDepth;
                ObserverLatitude = Utility.Utility.ReformatDouble(msg.MetaData.Observer.Latitude);
                ObserverLongitude = Utility.Utility.ReformatDouble(msg.MetaData.Observer.Longitude);
                ObserverElevation = Utility.Utility.ReformatDouble(msg.MetaData.Observer.Elevation);
            }
        }

        public class Equipment {
            public int Id { get; set; }
            public string Name { get; set; }
            public string Telescope { get; set; }
            public string Camera { get; set; }
            public string Focuser { get; set; }
            public string FilterWheel { get; set; }
            public string CaptureSoftware { get; set; }
            public string Hash { get; set; }

            /// <summary>
            /// Focal length in mm, and the pixel size in micrometers, as the server reports them.
            /// Null when the record has never had them filled in.
            ///
            /// These are what make two rigs different rather than two spellings of one: image scale
            /// is 206.265 * pixelSize / focalLength. A telescope with and without a reducer keeps one
            /// name and takes two focal lengths, and TELESCOP often carries the mount rather than the
            /// tube, so the numbers can be the only thing telling two records apart.
            /// </summary>
            public double? FocalLength { get; set; }

            public double? PixelSize { get; set; }

            public override string ToString() {
                // A named record shows its name and nothing else. The name already reads
                // "Esprit 120 + ZWO ASI2600MM-Pro @ 850 mm" — it is built from the telescope, the
                // camera and the focal length — so appending those again gave the dropdown a line
                // that repeated itself twice over.
                if (!string.IsNullOrEmpty(Name)) {
                    return Name.Trim();
                }

                var parts = new List<string>();
                if (!string.IsNullOrEmpty(Telescope)) parts.Add(Telescope);
                if (!string.IsNullOrEmpty(Camera)) parts.Add(Camera);
                if (parts.Count == 0) {
                    return $"Equipment {Id}";
                }

                // Unnamed, the telescope and camera can be identical for two different rigs — 298 mm
                // and 128 mm on the same mount and camera are two records — and picking the wrong
                // one here files a whole night under gear it was not shot with. The focal length is
                // what separates them.
                var label = string.Join(" - ", parts);
                if (FocalLength.HasValue && FocalLength.Value > 0) {
                    label += " @ " + FocalLength.Value.ToString("0") + " mm";
                }
                return label;
            }
        }

        public class Location {
            public int Id { get; set; }
            public string Name { get; set; }
            public string Description { get; set; }
            public double Longitude { get; set; }
            public double Latitude { get; set; }
            public double Altitude { get; set; }
            public string Timezone { get; set; }

            public override string ToString() {
                return !string.IsNullOrEmpty(Name) ? Name : $"Location {Id}";
            }
        }

        public class EquipmentListResponse {
            public bool Success { get; set; }
            public List<Equipment> Equipments { get; set; }
            public int Count { get; set; }
            public long Timestamp { get; set; }
        }

        public class LocationListResponse {
            public bool Success { get; set; }
            public List<Location> Locations { get; set; }
            public int Count { get; set; }
            public long Timestamp { get; set; }
        }

        public class ApiErrorResponse {
            public bool Success { get; set; }
            public string Error { get; set; }
            public string Message { get; set; }
            public long Timestamp { get; set; }
        }
    }
}