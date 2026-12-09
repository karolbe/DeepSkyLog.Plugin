using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// Pure, cross-platform frame-upload logic. No NINA or WPF types — extracted so it can be
    /// unit-tested on Linux. The plugin delegates here for everything the unit tests exercise.
    /// </summary>
    public static class UploadLogic {

        // ImageTypes.LIGHT / ImageTypes.SNAPSHOT live in NINA.Core.Enum; the values are just the
        // string image-type names, so the core holds copies rather than referencing NINA.
        private const string LightImageType = "LIGHT";
        private const string SnapshotImageType = "SNAPSHOT";

        /// <summary>
        /// Use LocalPath, not UrlDecode(AbsolutePath): AbsolutePath keeps a leading slash and a
        /// '+' in the path (e.g. a target folder named "M56+92"), and UrlDecode then turns that
        /// '+' into a space, producing a path that doesn't exist on disk. LocalPath resolves the
        /// file:// URI to the correct Windows path directly.
        /// </summary>
        public static string GetImageFilePath(Uri imageUri) {
            return imageUri.LocalPath;
        }

        /// <summary>Deterministic fallback key when the file cannot be hashed (unreadable/not yet flushed).</summary>
        public static string FallbackChecksum(string filePath, DateTime exposureStart) {
            string seed = (filePath ?? string.Empty) + "|" + exposureStart.ToString("o");
            using (var sha256 = SHA256.Create()) {
                byte[] hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(seed));
                return "nocks-" + Convert.ToHexString(hashBytes).ToLowerInvariant();
            }
        }

        /// <summary>The bytes hashed: the server and every uploader hash exactly this much.</summary>
        public const int ChecksumBytes = 50 * 1024;

        /// <summary>
        /// SHA-256 of the first 50 KB, lower-case hex. Null when the file is missing, empty, or still
        /// being written with less than 50 KB on disk; the caller then uses <see cref="FallbackChecksum"/>.
        /// </summary>
        public static string CalculateFileChecksum(string filePath) {
            try {
                if (!File.Exists(filePath)) {
                    return null;
                }
                try {
                    // No writer attached: the file is complete, so a short file is hashed whole.
                    using var complete = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return ChecksumOf(complete);
                } catch (IOException) {
                    // Still open for writing. Its first 50 KB are final once they are on disk, but
                    // anything shorter is a partial prefix no complete file would hash to.
                    using var writing = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    return ChecksumOf(writing, requireFull: true);
                }
            } catch {
                return null;
            }
        }

        /// <summary>
        /// SHA-256 of the stream's first 50 KB (or all of it when shorter), lower-case hex; null when
        /// empty. A single Read may return fewer bytes than asked, for instance while NINA is still
        /// writing the file, and hashing that short read gave a checksum no file upload could match,
        /// so this reads until it has 50 KB or the stream ends. With <paramref name="requireFull"/>,
        /// a stream that ends before 50 KB gives null instead of a hash of the shorter prefix.
        /// </summary>
        public static string ChecksumOf(Stream stream, bool requireFull = false) {
            byte[] buffer = new byte[ChecksumBytes];
            int bytesRead = stream.ReadAtLeast(buffer, ChecksumBytes, throwOnEndOfStream: false);
            if (bytesRead == 0 || (requireFull && bytesRead < ChecksumBytes)) {
                return null;
            }
            using (var sha256 = SHA256.Create()) {
                byte[] hashBytes = sha256.ComputeHash(buffer, 0, bytesRead);
                return Convert.ToHexString(hashBytes).ToLowerInvariant();
            }
        }

        /// <summary>
        /// Lights always upload; snapshots on their own switch; anything unclassified (null, unknown,
        /// calibration) follows the calibration switch. Commented-out type checks once let a night of
        /// flat-darks be filed under the previous night's target — pinned by tests.
        /// </summary>
        public static bool ShouldUploadImageType(string imageType, bool allowSnapshots, bool skipCalibrationFrames) {
            if (string.Equals(imageType, LightImageType, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
            if (string.Equals(imageType, SnapshotImageType, StringComparison.OrdinalIgnoreCase)) {
                return allowSnapshots;
            }
            return !skipCalibrationFrames;
        }

        public static string ReformatRA(string raString) {
            try {
                string pattern = @"(\d+):(\d+):(\d+)";
                if (Regex.IsMatch(raString, pattern)) {
                    Match match = Regex.Match(raString, pattern);
                    return $"{Zeros(match.Groups[1].Value)}h {Zeros(match.Groups[2].Value)}m {Zeros(match.Groups[3].Value)}s";
                } else {
                    return raString;
                }
            } catch {
                return "";
            }
        }

        public static string ReformatDEC(string decString) {
            return decString != null ? decString : "";
        }

        private static string Zeros(string value) {
            value = value.TrimStart('0');
            return (value == "") ? "0" : value;
        }
    }
}
