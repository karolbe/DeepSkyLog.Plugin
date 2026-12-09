using System;
using System.IO;
using System.Linq;
using DeepSkyLog.NINAPlugin;
using Xunit;

namespace DeepSkyLog.Plugin.Tests {

    public class GetImageFilePathTests {

        [Fact]
        public void PlusInTargetName_PreservedAsPlus() {
            var uri = new Uri(@"C:\Images\M56+92FlatWizard\frame.fits");
            Assert.Equal(@"C:\Images\M56+92FlatWizard\frame.fits", UploadLogic.GetImageFilePath(uri));
        }

        [Fact]
        public void SpacesInPath_Preserved() {
            var uri = new Uri(@"C:\Astro\Sh2-155 Cave\frame.fits");
            Assert.Equal(@"C:\Astro\Sh2-155 Cave\frame.fits", UploadLogic.GetImageFilePath(uri));
        }

        [Fact]
        public void UncPath_HostAndSharePreserved() {
            var uri = new Uri(@"\\nas\share\Images\frame.fits");
            Assert.Equal(@"\\nas\share\Images\frame.fits", UploadLogic.GetImageFilePath(uri));
        }

        [Fact]
        public void PlainLocalPath_RoundTrips() {
            var uri = new Uri(@"C:\Images\M42\frame.fits");
            Assert.Equal(@"C:\Images\M42\frame.fits", UploadLogic.GetImageFilePath(uri));
        }
    }

    public class FallbackChecksumTests {

        [Fact]
        public void SameInputs_ProduceSameHash() {
            var dt = new DateTime(2026, 7, 28, 22, 30, 0, DateTimeKind.Utc);
            var a = UploadLogic.FallbackChecksum(@"C:\Images\M56+92\frame.fits", dt);
            var b = UploadLogic.FallbackChecksum(@"C:\Images\M56+92\frame.fits", dt);
            Assert.Equal(a, b);
        }

        [Fact]
        public void DifferentPath_ProducesDifferentHash() {
            var dt = new DateTime(2026, 7, 28, 22, 30, 0, DateTimeKind.Utc);
            var a = UploadLogic.FallbackChecksum(@"C:\Images\frame1.fits", dt);
            var b = UploadLogic.FallbackChecksum(@"C:\Images\frame2.fits", dt);
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void DifferentTime_ProducesDifferentHash() {
            var dt1 = new DateTime(2026, 7, 28, 22, 30, 0, DateTimeKind.Utc);
            var dt2 = new DateTime(2026, 7, 28, 22, 31, 0, DateTimeKind.Utc);
            var a = UploadLogic.FallbackChecksum(@"C:\Images\frame.fits", dt1);
            var b = UploadLogic.FallbackChecksum(@"C:\Images\frame.fits", dt2);
            Assert.NotEqual(a, b);
        }

        [Fact]
        public void Result_StartsWithNocksPrefix() {
            var result = UploadLogic.FallbackChecksum(@"C:\Images\frame.fits",
                new DateTime(2026, 7, 28, 0, 0, 0, DateTimeKind.Utc));
            Assert.StartsWith("nocks-", result);
        }

        [Fact]
        public void NullPath_DoesNotThrow() {
            var result = UploadLogic.FallbackChecksum(null,
                new DateTime(2026, 7, 28, 0, 0, 0, DateTimeKind.Utc));
            Assert.StartsWith("nocks-", result);
        }
    }

    public class CalculateFileChecksumTests {

        /// <summary>Hands out at most a few bytes per Read, like a file still being written.</summary>
        private sealed class TricklingStream : MemoryStream {
            public TricklingStream(byte[] data) : base(data) { }
            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 777));
            public override int Read(Span<byte> buffer) => base.Read(buffer.Slice(0, Math.Min(buffer.Length, 777)));
        }

        [Fact]
        public void ShortReads_HashTheSameFirst50KbAsTheUploaders() {
            var data = Enumerable.Range(0, 200 * 1024).Select(i => (byte)(i * 31)).ToArray();
            var whole = UploadLogic.ChecksumOf(new MemoryStream(data));
            var trickled = UploadLogic.ChecksumOf(new TricklingStream(data));
            using var sha = System.Security.Cryptography.SHA256.Create();
            var expected = Convert.ToHexString(sha.ComputeHash(data, 0, 50 * 1024)).ToLowerInvariant();
            Assert.Equal(expected, whole);
            Assert.Equal(expected, trickled);
        }

        [Fact]
        public void FileShorterThan50Kb_HashesAllOfIt() {
            var data = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
            using var sha = System.Security.Cryptography.SHA256.Create();
            Assert.Equal(Convert.ToHexString(sha.ComputeHash(data)).ToLowerInvariant(),
                UploadLogic.ChecksumOf(new TricklingStream(data)));
        }

        [Fact]
        public void StillBeingWritten_ShortPrefixIsNotHashed() {
            // Less than 50 KB flushed: no complete file hashes to that prefix, so the caller falls back.
            var data = Enumerable.Range(0, 20 * 1024).Select(i => (byte)i).ToArray();
            Assert.Null(UploadLogic.ChecksumOf(new TricklingStream(data), requireFull: true));
        }

        [Fact]
        public void StillBeingWritten_Full50KbIsHashed() {
            var data = Enumerable.Range(0, 80 * 1024).Select(i => (byte)(i * 7)).ToArray();
            Assert.Equal(UploadLogic.ChecksumOf(new MemoryStream(data)),
                UploadLogic.ChecksumOf(new TricklingStream(data), requireFull: true));
        }

        [Fact]
        public void MissingFile_ReturnsNull() {
            var result = UploadLogic.CalculateFileChecksum(@"C:\DoesNotExist\frame.fits");
            Assert.Null(result);
        }

        [Fact]
        public void EmptyFile_ReturnsNull() {
            var path = Path.GetTempFileName();
            try {
                var result = UploadLogic.CalculateFileChecksum(path);
                Assert.Null(result);
            } finally {
                File.Delete(path);
            }
        }

        [Fact]
        public void ValidFile_ReturnsLowercaseHex64() {
            var path = Path.GetTempFileName();
            try {
                File.WriteAllBytes(path, new byte[1024]);
                var result = UploadLogic.CalculateFileChecksum(path);
                Assert.NotNull(result);
                Assert.Matches("^[0-9a-f]{64}$", result);
            } finally {
                File.Delete(path);
            }
        }

        [Fact]
        public void SameFile_ProducesSameHash() {
            var path = Path.GetTempFileName();
            try {
                File.WriteAllBytes(path, Enumerable.Range(0, 512).Select(i => (byte)i).ToArray());
                var a = UploadLogic.CalculateFileChecksum(path);
                var b = UploadLogic.CalculateFileChecksum(path);
                Assert.Equal(a, b);
            } finally {
                File.Delete(path);
            }
        }

        [Fact]
        public void OnlyFirst50KbHashed_LargerFileMatchesTruncated() {
            var path = Path.GetTempFileName();
            try {
                // Write 100 KB: first 50 KB = 0xAA, second 50 KB = 0xBB
                byte[] first = new byte[50 * 1024];
                byte[] second = new byte[50 * 1024];
                Array.Fill(first, (byte)0xAA);
                Array.Fill(second, (byte)0xBB);
                File.WriteAllBytes(path, first.Concat(second).ToArray());

                var hashFull = UploadLogic.CalculateFileChecksum(path);

                // Write only the first 50 KB to a second temp file
                var path2 = Path.GetTempFileName();
                try {
                    File.WriteAllBytes(path2, first);
                    var hashTruncated = UploadLogic.CalculateFileChecksum(path2);
                    Assert.Equal(hashFull, hashTruncated);
                } finally {
                    File.Delete(path2);
                }
            } finally {
                File.Delete(path);
            }
        }
    }

    public class ReformatRATests {

        [Theory]
        [InlineData("05:34:32", "5h 34m 32s")]
        [InlineData("00:00:00", "0h 0m 0s")]
        [InlineData("23:59:59", "23h 59m 59s")]
        [InlineData("01:02:03", "1h 2m 3s")]
        public void ValidHHmmss_FormatsCorrectly(string input, string expected) {
            Assert.Equal(expected, UploadLogic.ReformatRA(input));
        }

        [Fact]
        public void NonMatchingString_ReturnedAsIs() {
            Assert.Equal("invalid", UploadLogic.ReformatRA("invalid"));
        }

        [Fact]
        public void NullInput_ReturnsEmpty() {
            Assert.Equal("", UploadLogic.ReformatRA(null));
        }
    }

    /// <summary>
    /// A user's whole morning of flat-darks was uploaded under the previous night's target,
    /// because the type check that should have caught them sat commented out. These pin the
    /// decision so it cannot quietly lapse again.
    /// </summary>
    public class ShouldUploadImageTypeTests {

        private const bool AllowSnapshots = true;
        private const bool BlockSnapshots = false;
        private const bool SkipCalibration = true;
        private const bool KeepCalibration = false;

        [Theory]
        [InlineData("LIGHT")]
        [InlineData("light")]
        [InlineData("Light")]
        public void LightsAreAlwaysUploaded(string imageType) {
            Assert.True(UploadLogic.ShouldUploadImageType(imageType, BlockSnapshots, SkipCalibration));
            Assert.True(UploadLogic.ShouldUploadImageType(imageType, AllowSnapshots, KeepCalibration));
        }

        [Theory]
        [InlineData("FLAT")]
        [InlineData("DARK")]
        [InlineData("BIAS")]
        public void CalibrationIsSkippedByDefault(string imageType) {
            Assert.False(UploadLogic.ShouldUploadImageType(imageType, BlockSnapshots, SkipCalibration));
        }

        [Theory]
        [InlineData("FLAT")]
        [InlineData("DARK")]
        [InlineData("BIAS")]
        public void CalibrationIsUploadedWhenTheUserAsksForIt(string imageType) {
            Assert.True(UploadLogic.ShouldUploadImageType(imageType, BlockSnapshots, KeepCalibration));
        }

        [Fact]
        public void SnapshotsKeepTheirOwnSwitch() {
            Assert.True(UploadLogic.ShouldUploadImageType("SNAPSHOT", AllowSnapshots, SkipCalibration));
            Assert.False(UploadLogic.ShouldUploadImageType("SNAPSHOT", BlockSnapshots, SkipCalibration));
        }

        [Fact]
        public void SnapshotSwitchIsNotOverriddenByTheCalibrationSwitch() {
            // Turning calibration back on must not silently start sending snapshots too.
            Assert.False(UploadLogic.ShouldUploadImageType("SNAPSHOT", BlockSnapshots, KeepCalibration));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("SOMETHING_NINA_ADDED_LATER")]
        public void UnclassifiedFramesAreTreatedAsCalibration(string imageType) {
            Assert.False(UploadLogic.ShouldUploadImageType(imageType, BlockSnapshots, SkipCalibration));
            Assert.True(UploadLogic.ShouldUploadImageType(imageType, BlockSnapshots, KeepCalibration));
        }
    }
}
