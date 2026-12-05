using DeepSkyLog.NINAPlugin;
using Microsoft.Data.Sqlite;
using System;
using System.Linq;
using Xunit;

namespace DeepSkyLog.Plugin.Tests {

    /// <summary>
    /// Runs the reader against an in-memory database laid out like Target Scheduler's schema v23
    /// (initial schema plus migrations 1-23), with the columns TS has but the reader ignores left
    /// in, so a query that leans on column order or a dropped column would fail here.
    /// </summary>
    public class TargetSchedulerReaderTests : IDisposable {

        private const string Profile = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
        private const string OtherProfile = "11111111-2222-3333-4444-555555555555";

        private readonly SqliteConnection db;

        public TargetSchedulerReaderTests() {
            db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            TsTestDatabase.CreateSchema(db);

            Exec($@"
                INSERT INTO exposuretemplate (Id, profileId, name, filtername, defaultexposure, guid)
                VALUES (1, '{Profile}', 'Ha 300', 'Ha', 300, 'tpl-ha'),
                       (2, '{Profile}', 'OIII', 'OIII', 240, 'tpl-o3');

                INSERT INTO project (Id, profileId, name, description, state, priority, createdate,
                                     activedate, inactivedate, minimumaltitude, enablegrader,
                                     isMosaic, guid)
                VALUES (10, '{Profile.ToUpperInvariant()}', 'Veil Mosaic', 'two panels', 1, 2,
                        1700000000, 1700000100, 0, 30, 0, 1, 'proj-veil'),
                       (11, '{Profile}', 'M31', NULL, 0, 1, 1700000000, NULL, NULL, 20, 1, 0, 'proj-m31'),
                       (12, '{OtherProfile}', 'Other rig', NULL, 1, 1, 0, NULL, NULL, 0, 1, 0, 'proj-other');

                INSERT INTO target (Id, name, active, ra, dec, epochcode, rotation, roi, projectid, guid)
                VALUES (100, 'Veil Panel 2', 1, 20.85, 31.2, 2, 15.5, 100, 10, 'tgt-p2'),
                       (101, 'Veil Panel 1', 0, 20.80, 30.7, 2, 15.5, 100, 10, 'tgt-p1'),
                       (102, 'M31', 1, 0.7123, 41.27, 2, 0, 80, 11, 'tgt-m31'),
                       (103, 'Elsewhere', 1, 1, 1, 2, 0, 100, 12, 'tgt-other');

                INSERT INTO exposureplan (Id, profileId, exposure, desired, acquired, accepted,
                                          targetid, exposureTemplateId, enabled, guid)
                VALUES (1000, '{Profile}', -1, 40, 12, 10, 100, 1, 1, 'ep-1'),
                       (1001, '{Profile}', 180, 30, 5, 5, 100, 2, 0, 'ep-2'),
                       (1002, '{Profile}', 120, 20, 0, 0, 102, 1, NULL, 'ep-3'),
                       (1003, '{OtherProfile}', 60, 10, 1, 1, 103, 1, 1, 'ep-other');");
        }

        public void Dispose() => db.Dispose();

        private void Exec(string sql) {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        [Fact]
        public void ReadsOnlyTheRequestedProfileIgnoringGuidCase() {
            var snapshot = TargetSchedulerReader.Read(db, Profile);

            Assert.Equal(23, snapshot.SchemaVersion);
            Assert.Equal(new[] { "M31", "Veil Mosaic" }, snapshot.Projects.Select(p => p.Name));
            Assert.DoesNotContain(snapshot.Projects.SelectMany(p => p.Targets), t => t.Name == "Elsewhere");
        }

        [Fact]
        public void MapsProjectFields() {
            var veil = TargetSchedulerReader.Read(db, Profile).Projects.Single(p => p.Id == "proj-veil");

            Assert.Equal(10, veil.LocalId);
            Assert.Equal("ACTIVE", veil.State);
            Assert.Equal("HIGH", veil.Priority);
            Assert.True(veil.Mosaic);
            Assert.False(veil.GraderEnabled);
            Assert.Equal(1700000000000, veil.CreatedAt);
            Assert.Equal(1700000100000, veil.ActivatedAt);
            Assert.Null(veil.DeactivatedAt); // stored as 0 = unset
            Assert.Equal(30, veil.MinimumAltitude);

            var m31 = TargetSchedulerReader.Read(db, Profile).Projects.Single(p => p.Id == "proj-m31");
            Assert.Equal("DRAFT", m31.State);
            Assert.Equal("NORMAL", m31.Priority);
            Assert.False(m31.Mosaic);
        }

        [Fact]
        public void MosaicPanelsAreTheProjectsTargets() {
            var veil = TargetSchedulerReader.Read(db, Profile).Projects.Single(p => p.Mosaic);

            Assert.Equal(new[] { "Veil Panel 1", "Veil Panel 2" }, veil.Targets.Select(t => t.Name));
            var panel2 = veil.Targets.Single(t => t.Id == "tgt-p2");
            Assert.True(panel2.Active);
            Assert.Equal(20.85, panel2.RaHours);
            Assert.Equal(31.2, panel2.DecDegrees);
            Assert.Equal(15.5, panel2.Rotation);
            Assert.Equal(100, panel2.Roi);
            Assert.False(veil.Targets.Single(t => t.Id == "tgt-p1").Active);
        }

        [Fact]
        public void ExposurePlansCarryProgressAndResolveTemplateDefaultExposure() {
            var panel2 = TargetSchedulerReader.Read(db, Profile).Projects
                .SelectMany(p => p.Targets).Single(t => t.Id == "tgt-p2");

            var ha = panel2.ExposurePlans.Single(e => e.Filter == "Ha");
            Assert.Equal("Ha 300", ha.TemplateName);
            Assert.Equal(300, ha.ExposureSeconds); // -1 in the plan = template default
            Assert.Equal(40, ha.Desired);
            Assert.Equal(12, ha.Acquired);
            Assert.Equal(10, ha.Accepted);
            Assert.True(ha.Enabled);

            var o3 = panel2.ExposurePlans.Single(e => e.Filter == "OIII");
            Assert.Equal(180, o3.ExposureSeconds);
            Assert.False(o3.Enabled);
        }

        [Fact]
        public void NullEnabledFromBeforeTheColumnExistedCountsAsEnabled() {
            var m31 = TargetSchedulerReader.Read(db, Profile).Projects
                .SelectMany(p => p.Targets).Single(t => t.Id == "tgt-m31");

            Assert.True(m31.ExposurePlans.Single().Enabled);
        }

        [Fact]
        public void SendsEveryExposureTemplateOfTheProfileUsedOrNot() {
            Exec($"INSERT INTO exposuretemplate (Id, profileId, name, filtername, defaultexposure, guid) " +
                 $"VALUES (3, '{Profile}', 'L-Enhance', 'L-Enhance', 180, 'tpl-le'), (4, '{OtherProfile}', 'X', 'X', 1, 'tpl-x')");

            var templates = TargetSchedulerReader.Read(db, Profile).Templates;

            Assert.Equal(new[] { "Ha 300", "L-Enhance", "OIII" }, templates.Select(t => t.Name));
            Assert.Equal(180, templates.Single(t => t.Name == "L-Enhance").DefaultExposure);
        }

        [Fact]
        public void UnknownProfileGivesEmptySnapshot() {
            var snapshot = TargetSchedulerReader.Read(db, "no-such-profile");

            Assert.Empty(snapshot.Projects);
        }

        [Fact]
        public void RefusesSchemaOlderThanGuidColumns() {
            Exec("PRAGMA user_version = 21");

            Assert.Throws<NotSupportedException>(() => TargetSchedulerReader.Read(db, Profile));
        }

        [Fact]
        public void FingerprintChangesWithProgressButNotWithSendTime() {
            var first = TargetSchedulerReader.Read(db, Profile);
            first.SentAt = 1;
            var second = TargetSchedulerReader.Read(db, Profile);
            second.SentAt = 2;
            second.ClientVersion = "other";

            Assert.Equal(TargetSchedulerReader.Fingerprint(first), TargetSchedulerReader.Fingerprint(second));

            Exec("UPDATE exposureplan SET acquired = acquired + 1 WHERE Id = 1000");
            var third = TargetSchedulerReader.Read(db, Profile);

            Assert.NotEqual(TargetSchedulerReader.Fingerprint(first), TargetSchedulerReader.Fingerprint(third));
        }
    }
}
