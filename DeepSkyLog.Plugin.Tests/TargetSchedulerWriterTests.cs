using DeepSkyLog.NINAPlugin;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace DeepSkyLog.Plugin.Tests {

    public class TargetSchedulerWriterTests : IDisposable {

        private const string Profile = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
        private const string OtherProfile = "11111111-2222-3333-4444-555555555555";

        private readonly SqliteConnection db;

        public TargetSchedulerWriterTests() {
            db = new SqliteConnection("Data Source=:memory:");
            db.Open();
            TsTestDatabase.CreateSchema(db);
            Exec($@"
                INSERT INTO exposuretemplate (Id, profileId, name, filtername, defaultexposure, guid)
                VALUES (1, '{Profile}', 'Ha', 'Ha', 300, 'tpl-ha'), (2, '{Profile}', 'OIII', 'OIII', 300, 'tpl-o3');
                INSERT INTO project (Id, profileId, name, state, priority, isMosaic, guid)
                VALUES (10, '{Profile}', 'Veil', 1, 1, 1, 'proj-veil'),
                       (11, '{OtherProfile}', 'Other', 1, 1, 0, 'proj-other');
                INSERT INTO target (Id, name, active, ra, dec, epochcode, rotation, roi, projectid, guid)
                VALUES (100, 'Panel 1', 1, 20.80, 30.7, 2, 15.5, 90, 10, 'tgt-p1'),
                       (101, 'Panel 2', 1, 20.85, 31.2, 2, 15.5, 90, 10, 'tgt-p2'),
                       (200, 'Elsewhere', 1, 1, 1, 2, 0, 100, 11, 'tgt-other');
                INSERT INTO exposureplan (Id, profileId, exposure, desired, acquired, accepted, targetid,
                                          exposureTemplateId, enabled, guid)
                VALUES (1000, '{Profile}', -1, 40, 12, 10, 100, 1, 1, 'ep-p1-ha'),
                       (1001, '{Profile}', 180, 30, 5, 5, 100, 2, 0, 'ep-p1-o3'),
                       (2000, '{OtherProfile}', 60, 10, 1, 1, 200, 1, 1, 'ep-other');
                INSERT INTO overrideexposureorderitem (targetid, ""order"", action, referenceIdx)
                VALUES (100, 1, 0, 0), (100, 2, 1, NULL), (100, 3, 0, 1);");
        }

        public void Dispose() => db.Dispose();

        private void Exec(string sql) {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private object Scalar(string sql) {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        private static TsCommand Command(string type, object payload, string profile = Profile) =>
            new() { Id = 1, Type = type, ProfileId = profile, Payload = JObject.FromObject(payload) };

        // --- project state ---

        [Fact]
        public void ClosesAProjectAndStampsTheInactiveDate() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetProjectState,
                new SetProjectStatePayload { ProjectId = "proj-veil", State = "CLOSED", ExpectedState = "ACTIVE" }));

            Assert.True(result.Success, result.Message);
            Assert.Equal(3L, Scalar("SELECT state FROM project WHERE Id = 10"));
            Assert.NotNull(Scalar("SELECT inactivedate FROM project WHERE Id = 10"));
        }

        [Fact]
        public void LeavesTheStateAloneWhenItChangedSinceReview() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetProjectState,
                new SetProjectStatePayload { ProjectId = "proj-veil", State = "CLOSED", ExpectedState = "INACTIVE" }));

            Assert.False(result.Success);
            Assert.Equal(1L, Scalar("SELECT state FROM project WHERE Id = 10"));
        }

        [Fact]
        public void ApplyingTheSameStateChangeAgainSucceeds() {
            // Its result never reached DeepSkyLog, so it comes again with the now-stale expected state.
            var command = Command(TsCommand.SetProjectState,
                new SetProjectStatePayload { ProjectId = "proj-veil", State = "CLOSED", ExpectedState = "ACTIVE" });
            Assert.True(TargetSchedulerWriter.Apply(db, command).Success);

            var again = TargetSchedulerWriter.Apply(db, command);

            Assert.True(again.Success, again.Message);
            Assert.Equal(3L, Scalar("SELECT state FROM project WHERE Id = 10"));
        }

        [Fact]
        public void CannotChangeAnotherProfilesProjectState() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetProjectState,
                new SetProjectStatePayload { ProjectId = "proj-other", State = "CLOSED" }));

            Assert.False(result.Success);
            Assert.Equal(1L, Scalar("SELECT state FROM project WHERE Id = 11"));
        }

        // --- counts ---

        [Fact]
        public void SetsCountsWhenTheyStillMatchWhatWasReviewed() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = { new PlanCountUpdate {
                    PlanId = "ep-p1-ha", Desired = 60, Acquired = 20, Accepted = 20,
                    ExpectedDesired = 40, ExpectedAcquired = 12, ExpectedAccepted = 10 } }
            }));

            Assert.True(result.Success, result.Message);
            Assert.Equal(60L, Scalar("SELECT desired FROM exposureplan WHERE Id = 1000"));
            Assert.Equal(20L, Scalar("SELECT acquired FROM exposureplan WHERE Id = 1000"));
            Assert.Equal(20L, Scalar("SELECT accepted FROM exposureplan WHERE Id = 1000"));
        }

        [Fact]
        public void NullCountsAreLeftAlone() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = { new PlanCountUpdate { PlanId = "ep-p1-ha", Desired = 99 } }
            }));

            Assert.True(result.Success, result.Message);
            Assert.Equal(99L, Scalar("SELECT desired FROM exposureplan WHERE Id = 1000"));
            Assert.Equal(12L, Scalar("SELECT acquired FROM exposureplan WHERE Id = 1000"));
        }

        [Fact]
        public void RefusesEverythingWhenTsMovedOnSinceReview() {
            // A frame landed after the user confirmed: acquired is 12, they saw 11.
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = {
                    new PlanCountUpdate { PlanId = "ep-p1-o3", Desired = 50, ExpectedDesired = 30 },
                    new PlanCountUpdate { PlanId = "ep-p1-ha", Acquired = 40, ExpectedAcquired = 11 }
                }
            }));

            Assert.False(result.Success);
            Assert.Contains("acquired is now 12", result.Message);
            Assert.Equal(30L, Scalar("SELECT desired FROM exposureplan WHERE Id = 1001")); // rolled back
        }

        [Fact]
        public void ApplyingTheSameCountsAgainSucceeds() {
            var command = Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = {
                    new PlanCountUpdate { PlanId = "ep-p1-ha", Desired = 60, ExpectedDesired = 40 },
                    new PlanCountUpdate { PlanId = "ep-p1-o3", Accepted = 9, ExpectedAccepted = 5 }
                }
            });
            Assert.True(TargetSchedulerWriter.Apply(db, command).Success);

            var again = TargetSchedulerWriter.Apply(db, command);

            Assert.True(again.Success, again.Message);
            Assert.Equal(60L, Scalar("SELECT desired FROM exposureplan WHERE Id = 1000"));
            Assert.Equal(9L, Scalar("SELECT accepted FROM exposureplan WHERE Id = 1001"));
        }

        [Fact]
        public void CannotTouchAnotherProfilesPlans() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = { new PlanCountUpdate { PlanId = "ep-other", Desired = 999 } }
            }));

            Assert.False(result.Success);
            Assert.Equal(10L, Scalar("SELECT desired FROM exposureplan WHERE Id = 2000"));
        }

        [Fact]
        public void RefusesUnknownSchemaVersion() {
            Exec("PRAGMA user_version = 24");

            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.SetPlanCounts, new SetPlanCountsPayload {
                Plans = { new PlanCountUpdate { PlanId = "ep-p1-ha", Desired = 1 } }
            }));

            Assert.False(result.Success);
            Assert.Equal(40L, Scalar("SELECT desired FROM exposureplan WHERE Id = 1000"));
        }

        // --- new targets ---

        private static AddTargetsPayload NewPanels(params NewTsTarget[] targets) {
            var payload = new AddTargetsPayload { ProjectId = "proj-veil", SourceTargetId = "tgt-p1" };
            payload.Targets.AddRange(targets);
            return payload;
        }

        [Fact]
        public void AddsPanelsCopyingTheSourcePanelsPlansAndExposureOrder() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets,
                NewPanels(new NewTsTarget { Id = "new-p3", Name = "Panel 3", RaHours = 20.9, DecDegrees = 31.7 })));

            Assert.True(result.Success, result.Message);
            long id = (long)Scalar("SELECT Id FROM target WHERE guid = 'new-p3'");
            Assert.Equal(10L, Scalar($"SELECT projectid FROM target WHERE Id = {id}"));
            Assert.Equal(1L, Scalar($"SELECT active FROM target WHERE Id = {id}"));
            Assert.Equal(15.5, Scalar($"SELECT rotation FROM target WHERE Id = {id}")); // source's
            Assert.Equal(90.0, Scalar($"SELECT roi FROM target WHERE Id = {id}"));
            Assert.Equal(20.9, Scalar($"SELECT ra FROM target WHERE Id = {id}"));

            // Same plans, same order, counts reset, fresh GUIDs.
            Assert.Equal("1,-1,40,0,0,1|2,180,30,0,0,0", Rows($@"
                SELECT exposureTemplateId || ',' || CAST(exposure AS INTEGER) || ',' || desired || ',' ||
                       acquired || ',' || accepted || ',' || enabled
                FROM exposureplan WHERE targetid = {id} ORDER BY Id"));
            Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM exposureplan WHERE targetid = {id} AND guid LIKE 'ep-%'"));
            Assert.Equal(Profile, Scalar($"SELECT DISTINCT profileId FROM exposureplan WHERE targetid = {id}"));

            Assert.Equal("1,0,0|2,1,|3,0,1", Rows($@"
                SELECT ""order"" || ',' || action || ',' || IFNULL(referenceIdx, '')
                FROM overrideexposureorderitem WHERE targetid = {id} ORDER BY ""order"""));
        }

        [Fact]
        public void ExplicitRotationWins() {
            TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets, NewPanels(
                new NewTsTarget { Id = "new-p3", Name = "Panel 3", RaHours = 20.9, DecDegrees = 31.7, Rotation = 90 })));

            Assert.Equal(90.0, Scalar("SELECT rotation FROM target WHERE guid = 'new-p3'"));
        }

        [Fact]
        public void DeliveredTwiceAddsOnce() {
            var command = Command(TsCommand.AddTargets,
                NewPanels(new NewTsTarget { Id = "new-p3", Name = "Panel 3", RaHours = 20.9, DecDegrees = 31.7 }));

            TargetSchedulerWriter.Apply(db, command);
            var second = TargetSchedulerWriter.Apply(db, command);

            Assert.True(second.Success);
            Assert.Contains("already present", second.Message);
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM target WHERE guid = 'new-p3'"));
        }

        [Fact]
        public void TakenNamesGetANumber() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets,
                NewPanels(new NewTsTarget { Id = "new-x", Name = "Panel 2", RaHours = 20.9, DecDegrees = 31.7 })));

            Assert.True(result.Success, result.Message);
            Assert.Equal("Panel 2 (2)", Scalar("SELECT name FROM target WHERE guid = 'new-x'"));
        }

        [Fact]
        public void RefusesAProjectInAnotherProfile() {
            var payload = NewPanels(new NewTsTarget { Id = "new-x", Name = "X", RaHours = 1, DecDegrees = 1 });
            payload.ProjectId = "proj-other";
            payload.SourceTargetId = "tgt-other";

            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets, payload));

            Assert.False(result.Success);
            Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM target WHERE guid = 'new-x'"));
        }

        [Fact]
        public void RefusesBadCoordinatesBeforeWritingAnything() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets, NewPanels(
                new NewTsTarget { Id = "ok", Name = "Fine", RaHours = 20.9, DecDegrees = 31.7 },
                new NewTsTarget { Id = "bad", Name = "Bad", RaHours = 25, DecDegrees = 31.7 })));

            Assert.False(result.Success);
            Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM target WHERE guid IN ('ok', 'bad')"));
        }

        [Fact]
        public void AddedPanelsShowUpInTheNextSnapshot() {
            TargetSchedulerWriter.Apply(db, Command(TsCommand.AddTargets,
                NewPanels(new NewTsTarget { Id = "new-p3", Name = "Panel 3", RaHours = 20.9, DecDegrees = 31.7 })));

            var veil = TargetSchedulerReader.Read(db, Profile).Projects.Single(p => p.Id == "proj-veil");
            var panel3 = veil.Targets.Single(t => t.Id == "new-p3");
            Assert.Equal(new[] { "Ha", "OIII" }, panel3.ExposurePlans.Select(e => e.Filter));
            Assert.Equal(300, panel3.ExposurePlans[0].ExposureSeconds); // template default resolved
        }

        // --- new projects ---

        private CreateProjectPayload NewProject(params NewTsTarget[] targets) {
            Exec($@"UPDATE project SET minimumtime = 45, minimumaltitude = 25, meridianwindow = 60, enablegrader = 0
                    WHERE Id = 10;
                    INSERT INTO ruleweight (name, weight, projectid) VALUES ('Meridian Window Priority', 75, 10),
                                                                          ('Project Priority', 50, 10);");
            var payload = new CreateProjectPayload {
                ProjectId = "proj-new", Name = "IC 63", Description = "from DeepSkyLog", Mosaic = false,
                SettingsFromProjectId = "proj-veil"
            };
            payload.Targets.AddRange(targets);
            payload.Plans.Add(new NewTsPlan { TemplateName = "Ha", Filter = "Ha", ExposureSeconds = 300, Desired = 40 });
            payload.Plans.Add(new NewTsPlan { TemplateName = null, Filter = "oiii", ExposureSeconds = 180, Desired = 20 });
            return payload;
        }

        [Fact]
        public void CreatesADraftProjectWithCopiedSettingsWeightsTargetsAndPlans() {
            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.CreateProject,
                NewProject(new NewTsTarget { Id = "t-ic63", Name = "IC 63", RaHours = 1.0, DecDegrees = 60.9, Rotation = 10 })));

            Assert.True(result.Success, result.Message);
            long p = (long)Scalar("SELECT Id FROM project WHERE guid = 'proj-new'");
            Assert.Equal(0L, Scalar($"SELECT state FROM project WHERE Id = {p}"));     // Draft
            Assert.Equal(1L, Scalar($"SELECT priority FROM project WHERE Id = {p}"));  // Normal
            Assert.Equal(45L, Scalar($"SELECT minimumtime FROM project WHERE Id = {p}"));
            Assert.Equal(0L, Scalar($"SELECT enablegrader FROM project WHERE Id = {p}"));
            Assert.Equal(Profile, Scalar($"SELECT profileId FROM project WHERE Id = {p}"));
            Assert.Equal(2L, Scalar($"SELECT COUNT(*) FROM ruleweight WHERE projectid = {p}"));

            long t = (long)Scalar("SELECT Id FROM target WHERE guid = 't-ic63'");
            Assert.Equal(p, Scalar($"SELECT projectid FROM target WHERE Id = {t}"));
            // Ha 300 s equals the template default, so it stays "default" (-1); OIII found by filter.
            Assert.Equal("1,-1,40|2,180,20", Rows($@"
                SELECT exposureTemplateId || ',' || CAST(exposure AS INTEGER) || ',' || desired
                FROM exposureplan WHERE targetid = {t} ORDER BY Id"));
        }

        [Fact]
        public void CreatedProjectShowsUpInTheNextSnapshotAsDraft() {
            TargetSchedulerWriter.Apply(db, Command(TsCommand.CreateProject,
                NewProject(new NewTsTarget { Id = "t1", Name = "Panel 1", RaHours = 1.0, DecDegrees = 60.9 },
                           new NewTsTarget { Id = "t2", Name = "Panel 1", RaHours = 1.1, DecDegrees = 60.9 })));

            var created = TargetSchedulerReader.Read(db, Profile).Projects.Single(x => x.Id == "proj-new");
            Assert.Equal("DRAFT", created.State);
            Assert.Equal(new[] { "Panel 1", "Panel 1 (2)" }, created.Targets.Select(x => x.Name).OrderBy(x => x));
        }

        [Fact]
        public void DeliveredTwiceCreatesOnce() {
            var command = Command(TsCommand.CreateProject,
                NewProject(new NewTsTarget { Id = "t1", Name = "IC 63", RaHours = 1.0, DecDegrees = 60.9 }));
            TargetSchedulerWriter.Apply(db, command);
            var second = TargetSchedulerWriter.Apply(db, command);

            Assert.True(second.Success);
            Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM project WHERE guid = 'proj-new'"));
        }

        [Fact]
        public void RefusesAFilterWithNoTemplateAndWritesNothing() {
            var payload = NewProject(new NewTsTarget { Id = "t1", Name = "IC 63", RaHours = 1.0, DecDegrees = 60.9 });
            payload.Plans.Add(new NewTsPlan { Filter = "SII", ExposureSeconds = 300, Desired = 10 });

            var result = TargetSchedulerWriter.Apply(db, Command(TsCommand.CreateProject, payload));

            Assert.False(result.Success);
            Assert.Contains("SII", result.Message);
            Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM project WHERE guid = 'proj-new'"));
        }

        [Fact]
        public void RefusesSettingsFromAnotherProfile() {
            var payload = NewProject(new NewTsTarget { Id = "t1", Name = "IC 63", RaHours = 1.0, DecDegrees = 60.9 });
            payload.SettingsFromProjectId = "proj-other";

            Assert.False(TargetSchedulerWriter.Apply(db, Command(TsCommand.CreateProject, payload)).Success);
        }

        private string Rows(string sql) {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(reader.GetString(0));
            return string.Join("|", rows);
        }
    }
}
