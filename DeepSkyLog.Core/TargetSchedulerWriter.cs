using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// One change DeepSkyLog asks the plugin to make to Target Scheduler, as fetched from
    /// GET /api/v1/nina/target-scheduler/commands. Each is applied whole or not at all.
    /// </summary>
    public class TsCommand {

        public const string SetPlanCounts = "SET_PLAN_COUNTS";
        public const string AddTargets = "ADD_TARGETS";
        public const string CreateProject = "CREATE_PROJECT";
        public const string SetProjectState = "SET_PROJECT_STATE";

        [JsonProperty("id")]
        public long Id { get; set; }

        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("profileId")]
        public string ProfileId { get; set; }

        /// <summary>Type-specific: <see cref="SetPlanCountsPayload"/> or <see cref="AddTargetsPayload"/>.</summary>
        [JsonProperty("payload")]
        public Newtonsoft.Json.Linq.JObject Payload { get; set; }
    }

    public class TsCommandList {
        [JsonProperty("commands")]
        public List<TsCommand> Commands { get; set; } = new();
    }

    public class TsCommandResult {
        [JsonProperty("success")]
        public bool Success { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; }
    }

    /// <summary>New counts for exposure plans. A null value leaves that count alone.</summary>
    public class SetPlanCountsPayload {
        [JsonProperty("plans")]
        public List<PlanCountUpdate> Plans { get; set; } = new();
    }

    public class PlanCountUpdate {

        /// <summary>The exposure plan's TS GUID.</summary>
        [JsonProperty("planId")]
        public string PlanId { get; set; }

        [JsonProperty("desired")]
        public int? Desired { get; set; }

        [JsonProperty("acquired")]
        public int? Acquired { get; set; }

        [JsonProperty("accepted")]
        public int? Accepted { get; set; }

        // What the user saw when they confirmed. If TS has moved on since (a frame landed, someone
        // edited the plan in NINA), the change is refused rather than applied over the top.

        [JsonProperty("expectedDesired")]
        public int? ExpectedDesired { get; set; }

        [JsonProperty("expectedAcquired")]
        public int? ExpectedAcquired { get; set; }

        [JsonProperty("expectedAccepted")]
        public int? ExpectedAccepted { get; set; }
    }

    /// <summary>A project's new state, e.g. Closed when DeepSkyLog marks the project Completed.</summary>
    public class SetProjectStatePayload {

        /// <summary>The project's TS GUID.</summary>
        [JsonProperty("projectId")]
        public string ProjectId { get; set; }

        /// <summary>DRAFT, ACTIVE, INACTIVE or CLOSED.</summary>
        [JsonProperty("state")]
        public string State { get; set; }

        /// <summary>The state the user saw; if TS has another one now, nothing is changed.</summary>
        [JsonProperty("expectedState")]
        public string ExpectedState { get; set; }
    }

    /// <summary>New targets for an existing project, e.g. panels added to a mosaic.</summary>
    public class AddTargetsPayload {

        [JsonProperty("projectId")]
        public string ProjectId { get; set; }

        /// <summary>The target whose exposure plans and exposure order the new ones copy.</summary>
        [JsonProperty("sourceTargetId")]
        public string SourceTargetId { get; set; }

        [JsonProperty("targets")]
        public List<NewTsTarget> Targets { get; set; } = new();
    }

    public class NewTsTarget {

        /// <summary>
        /// GUID chosen by DeepSkyLog, so a command delivered twice adds the target once: a target
        /// with this GUID already present is skipped, not duplicated.
        /// </summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("raHours")]
        public double RaHours { get; set; }

        [JsonProperty("decDegrees")]
        public double DecDegrees { get; set; }

        /// <summary>Position angle in degrees; the source target's when null.</summary>
        [JsonProperty("rotation")]
        public double? Rotation { get; set; }
    }

    /// <summary>
    /// A new Target Scheduler project, created Draft. Settings and scoring weights are copied from
    /// an existing project on the same profile, as TS itself starts new projects from defaults.
    /// </summary>
    public class CreateProjectPayload {

        /// <summary>GUID chosen by DeepSkyLog; a project with it already present is not created again.</summary>
        [JsonProperty("projectId")]
        public string ProjectId { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("description")]
        public string Description { get; set; }

        [JsonProperty("mosaic")]
        public bool Mosaic { get; set; }

        /// <summary>The existing TS project whose settings and scoring weights the new one copies.</summary>
        [JsonProperty("settingsFromProjectId")]
        public string SettingsFromProjectId { get; set; }

        [JsonProperty("targets")]
        public List<NewTsTarget> Targets { get; set; } = new();

        [JsonProperty("plans")]
        public List<NewTsPlan> Plans { get; set; } = new();
    }

    /// <summary>An exposure plan every new target gets: an existing exposure template and a goal.</summary>
    public class NewTsPlan {

        /// <summary>Exposure template by name; when no template has it, the first one for the filter.</summary>
        [JsonProperty("templateName")]
        public string TemplateName { get; set; }

        [JsonProperty("filter")]
        public string Filter { get; set; }

        /// <summary>Seconds; null keeps the template's default exposure.</summary>
        [JsonProperty("exposureSeconds")]
        public double? ExposureSeconds { get; set; }

        [JsonProperty("desired")]
        public int Desired { get; set; }
    }

    public class TsWriteResult {
        public bool Success { get; private set; }
        public string Message { get; private set; }

        public static TsWriteResult Ok(string message) => new() { Success = true, Message = message };
        public static TsWriteResult Fail(string message) => new() { Success = false, Message = message };
    }

    /// <summary>
    /// Changes Target Scheduler's database the way Target Scheduler itself would. The TS author
    /// documents live updates as supported: TS reads the database afresh on every planning cycle.
    ///
    /// <para>Every operation runs in one transaction and is all-or-nothing. Rows are only touched
    /// within the given NINA profile. New targets mirror TS's own "paste target": the target's
    /// fields, its exposure plans with acquired/accepted reset to 0, and its exposure order
    /// overrides; no filter cadence rows, which TS regenerates itself when there are none.</para>
    /// </summary>
    public static class TargetSchedulerWriter {

        /// <summary>Schema versions whose layout this writer was checked against.</summary>
        public static bool CanWrite(int schemaVersion) =>
            schemaVersion >= TargetSchedulerReader.MinSchemaVersion
            && schemaVersion <= TargetSchedulerReader.MaxKnownSchemaVersion;

        public static TsWriteResult Apply(DbConnection connection, TsCommand command) {
            if (command == null || command.Payload == null) {
                return TsWriteResult.Fail("Empty command");
            }
            int version = TargetSchedulerReader.ReadSchemaVersion(connection);
            if (!CanWrite(version)) {
                return TsWriteResult.Fail(
                    $"Target Scheduler database schema v{version} is not one this plugin version can change safely");
            }

            return command.Type switch {
                TsCommand.SetPlanCounts => SetPlanCountsOp(connection, command.ProfileId,
                    command.Payload.ToObject<SetPlanCountsPayload>()),
                TsCommand.AddTargets => AddTargetsOp(connection, command.ProfileId,
                    command.Payload.ToObject<AddTargetsPayload>()),
                TsCommand.CreateProject => CreateProjectOp(connection, command.ProfileId,
                    command.Payload.ToObject<CreateProjectPayload>()),
                TsCommand.SetProjectState => SetProjectStateOp(connection, command.ProfileId,
                    command.Payload.ToObject<SetProjectStatePayload>()),
                _ => TsWriteResult.Fail($"Unknown command type '{command.Type}'")
            };
        }

        public static TsWriteResult SetPlanCountsOp(DbConnection connection, string profileId, SetPlanCountsPayload payload) {
            if (payload?.Plans == null || payload.Plans.Count == 0) {
                return TsWriteResult.Fail("No exposure plans to change");
            }

            using DbTransaction tx = connection.BeginTransaction();
            var conflicts = new List<string>();
            int changed = 0;

            foreach (PlanCountUpdate update in payload.Plans) {
                if (update.Desired < 0 || update.Acquired < 0 || update.Accepted < 0) {
                    return TsWriteResult.Fail("Counts cannot be negative");
                }

                long? planRowId = null;
                int desired = 0, acquired = 0, accepted = 0;
                string label = update.PlanId;
                using (DbCommand read = Command(connection, tx, @"
                    SELECT ep.Id, ep.desired, ep.acquired, ep.accepted, t.name, et.filtername
                    FROM exposureplan ep
                    JOIN target t ON t.Id = ep.targetid
                    JOIN project p ON p.Id = t.projectid
                    LEFT JOIN exposuretemplate et ON et.Id = ep.exposureTemplateId
                    WHERE ep.guid = @guid AND lower(p.profileId) = lower(@profileId)",
                    ("@guid", update.PlanId), ("@profileId", profileId)))
                using (DbDataReader row = read.ExecuteReader()) {
                    if (row.Read()) {
                        planRowId = row.GetInt64(0);
                        desired = ToInt(row, 1);
                        acquired = ToInt(row, 2);
                        accepted = ToInt(row, 3);
                        label = $"{Text(row, 4)} {Text(row, 5)}".Trim();
                    }
                }
                if (planRowId == null) {
                    tx.Rollback();
                    return TsWriteResult.Fail($"Exposure plan {update.PlanId} no longer exists in Target Scheduler");
                }

                // Already holding the new values: this change was applied before (its result never
                // reached DeepSkyLog, so it came again) and the expected values are naturally stale.
                bool alreadyApplied = (update.Desired ?? desired) == desired
                                      && (update.Acquired ?? acquired) == acquired
                                      && (update.Accepted ?? accepted) == accepted;
                if (!alreadyApplied) {
                    if (update.ExpectedDesired.HasValue && update.ExpectedDesired != desired) {
                        conflicts.Add($"{label}: desired is now {desired}, was {update.ExpectedDesired}");
                    }
                    if (update.ExpectedAcquired.HasValue && update.ExpectedAcquired != acquired) {
                        conflicts.Add($"{label}: acquired is now {acquired}, was {update.ExpectedAcquired}");
                    }
                    if (update.ExpectedAccepted.HasValue && update.ExpectedAccepted != accepted) {
                        conflicts.Add($"{label}: accepted is now {accepted}, was {update.ExpectedAccepted}");
                    }
                }

                using DbCommand write = Command(connection, tx, @"
                    UPDATE exposureplan
                    SET desired = @desired, acquired = @acquired, accepted = @accepted
                    WHERE Id = @id",
                    ("@desired", update.Desired ?? desired),
                    ("@acquired", update.Acquired ?? acquired),
                    ("@accepted", update.Accepted ?? accepted),
                    ("@id", planRowId.Value));
                changed += write.ExecuteNonQuery();
            }

            if (conflicts.Count > 0) {
                tx.Rollback();
                return TsWriteResult.Fail("Target Scheduler changed since this was reviewed, nothing was applied: "
                                          + string.Join("; ", conflicts));
            }

            tx.Commit();
            return TsWriteResult.Ok($"Updated {changed} exposure plan(s)");
        }

        /// <summary>Target Scheduler's project states, in the order it stores them (0 = Draft).</summary>
        private static readonly string[] ProjectStates = { "DRAFT", "ACTIVE", "INACTIVE", "CLOSED" };

        public static TsWriteResult SetProjectStateOp(DbConnection connection, string profileId, SetProjectStatePayload payload) {
            int state = Array.IndexOf(ProjectStates, payload?.State?.ToUpperInvariant());
            if (string.IsNullOrEmpty(payload?.ProjectId) || state < 0) {
                return TsWriteResult.Fail("No project or unknown state");
            }

            using DbTransaction tx = connection.BeginTransaction();
            long? rowId = null;
            int current = -1;
            string name = payload.ProjectId;
            using (DbCommand read = Command(connection, tx, @"
                SELECT Id, state, name FROM project
                WHERE guid = @guid AND lower(profileId) = lower(@profileId)",
                ("@guid", payload.ProjectId), ("@profileId", profileId)))
            using (DbDataReader row = read.ExecuteReader()) {
                if (row.Read()) {
                    rowId = row.GetInt64(0);
                    current = ToInt(row, 1);
                    name = Text(row, 2);
                }
            }
            if (rowId == null) {
                tx.Rollback();
                return TsWriteResult.Fail($"Project {payload.ProjectId} no longer exists in Target Scheduler");
            }
            string currentName = current >= 0 && current < ProjectStates.Length ? ProjectStates[current] : current.ToString(CultureInfo.InvariantCulture);
            // Checked before the expected state: a change applied earlier whose result never reached
            // DeepSkyLog comes again, and by then the expected state is naturally stale.
            if (current == state) {
                tx.Rollback();
                return TsWriteResult.Ok($"{name} is already {currentName}");
            }
            if (!string.IsNullOrEmpty(payload.ExpectedState)
                && !string.Equals(payload.ExpectedState, currentName, StringComparison.OrdinalIgnoreCase)) {
                tx.Rollback();
                return TsWriteResult.Fail($"Target Scheduler changed since this was reviewed, nothing was applied: "
                                          + $"{name} is now {currentName}, was {payload.ExpectedState}");
            }

            // Like Target Scheduler itself: activating stamps the active date, leaving Active the inactive date.
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string dates = state == 1 ? ", activedate = @now" : state >= 2 ? ", inactivedate = @now" : "";
            using (DbCommand write = Command(connection, tx, $"UPDATE project SET state = @state{dates} WHERE Id = @id",
                ("@state", state), ("@now", now), ("@id", rowId.Value))) {
                write.ExecuteNonQuery();
            }
            tx.Commit();
            return TsWriteResult.Ok($"{name}: {currentName} -> {ProjectStates[state]}");
        }

        public static TsWriteResult AddTargetsOp(DbConnection connection, string profileId, AddTargetsPayload payload) {
            if (payload?.Targets == null || payload.Targets.Count == 0) {
                return TsWriteResult.Fail("No targets to add");
            }
            foreach (NewTsTarget t in payload.Targets) {
                if (string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(t.Name)) {
                    return TsWriteResult.Fail("Every new target needs an id and a name");
                }
                if (t.RaHours < 0 || t.RaHours >= 24 || t.DecDegrees < -90 || t.DecDegrees > 90) {
                    return TsWriteResult.Fail($"Coordinates out of range for '{t.Name}'");
                }
            }

            using DbTransaction tx = connection.BeginTransaction();

            long projectRowId;
            string storedProfileId;
            using (DbCommand read = Command(connection, tx,
                "SELECT Id, profileId FROM project WHERE guid = @guid AND lower(profileId) = lower(@profileId)",
                ("@guid", payload.ProjectId), ("@profileId", profileId)))
            using (DbDataReader row = read.ExecuteReader()) {
                if (!row.Read()) {
                    tx.Rollback();
                    return TsWriteResult.Fail($"Project {payload.ProjectId} no longer exists in Target Scheduler");
                }
                projectRowId = row.GetInt64(0);
                storedProfileId = Text(row, 1);
            }

            long sourceRowId;
            long epochCode;
            double? sourceRotation, sourceRoi;
            using (DbCommand read = Command(connection, tx,
                "SELECT Id, epochcode, rotation, roi FROM target WHERE guid = @guid AND projectid = @project",
                ("@guid", payload.SourceTargetId), ("@project", projectRowId)))
            using (DbDataReader row = read.ExecuteReader()) {
                if (!row.Read()) {
                    tx.Rollback();
                    return TsWriteResult.Fail("The panel to copy exposure plans from is no longer in that project");
                }
                sourceRowId = row.GetInt64(0);
                epochCode = row.IsDBNull(1) ? 2 : Convert.ToInt64(row.GetValue(1), CultureInfo.InvariantCulture);
                sourceRotation = ToDouble(row, 2);
                sourceRoi = ToDouble(row, 3);
            }

            // Plans in Id order: TS orders them that way, and override exposure orders refer to
            // plans by their index in that order, so copying in the same order keeps them valid.
            var plans = new List<(long? templateId, double exposure, int desired, int enabled)>();
            using (DbCommand read = Command(connection, tx,
                "SELECT exposureTemplateId, exposure, desired, enabled FROM exposureplan WHERE targetid = @t ORDER BY Id",
                ("@t", sourceRowId)))
            using (DbDataReader row = read.ExecuteReader()) {
                while (row.Read()) {
                    plans.Add((row.IsDBNull(0) ? null : Convert.ToInt64(row.GetValue(0), CultureInfo.InvariantCulture),
                               ToDouble(row, 1) ?? -1, ToInt(row, 2), row.IsDBNull(3) ? 1 : ToInt(row, 3)));
                }
            }

            var overrides = new List<(long order, long action, long? referenceIdx)>();
            using (DbCommand read = Command(connection, tx,
                "SELECT \"order\", action, referenceIdx FROM overrideexposureorderitem WHERE targetid = @t ORDER BY \"order\"",
                ("@t", sourceRowId)))
            using (DbDataReader row = read.ExecuteReader()) {
                while (row.Read()) {
                    overrides.Add((Convert.ToInt64(row.GetValue(0), CultureInfo.InvariantCulture),
                                   Convert.ToInt64(row.GetValue(1), CultureInfo.InvariantCulture),
                                   row.IsDBNull(2) ? null : Convert.ToInt64(row.GetValue(2), CultureInfo.InvariantCulture)));
                }
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (DbCommand read = Command(connection, tx,
                "SELECT name FROM target WHERE projectid = @project", ("@project", projectRowId)))
            using (DbDataReader row = read.ExecuteReader()) {
                while (row.Read()) names.Add(Text(row, 0));
            }

            var added = new List<string>();
            int skipped = 0;
            foreach (NewTsTarget t in payload.Targets) {
                using (DbCommand exists = Command(connection, tx,
                    "SELECT COUNT(*) FROM target WHERE guid = @guid", ("@guid", t.Id))) {
                    if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) {
                        skipped++; // Already applied by an earlier delivery of this command.
                        continue;
                    }
                }

                string name = UniqueName(names, t.Name.Trim());
                names.Add(name);

                using (DbCommand insert = Command(connection, tx, @"
                    INSERT INTO target (name, active, ra, dec, epochcode, rotation, roi, projectid, guid)
                    VALUES (@name, 1, @ra, @dec, @epoch, @rotation, @roi, @project, @guid)",
                    ("@name", name), ("@ra", t.RaHours), ("@dec", t.DecDegrees), ("@epoch", epochCode),
                    ("@rotation", (object)t.Rotation ?? (object)sourceRotation ?? 0.0),
                    ("@roi", (object)sourceRoi ?? 100.0), ("@project", projectRowId), ("@guid", t.Id))) {
                    insert.ExecuteNonQuery();
                }
                long targetRowId;
                using (DbCommand id = Command(connection, tx, "SELECT last_insert_rowid()")) {
                    targetRowId = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
                }

                foreach (var plan in plans) {
                    using DbCommand insert = Command(connection, tx, @"
                        INSERT INTO exposureplan (profileId, exposure, desired, acquired, accepted, targetid,
                                                  exposureTemplateId, enabled, guid)
                        VALUES (@profile, @exposure, @desired, 0, 0, @target, @template, @enabled, @guid)",
                        ("@profile", storedProfileId), ("@exposure", plan.exposure), ("@desired", plan.desired),
                        ("@target", targetRowId), ("@template", (object)plan.templateId ?? DBNull.Value),
                        ("@enabled", plan.enabled), ("@guid", Guid.NewGuid().ToString()));
                    insert.ExecuteNonQuery();
                }
                foreach (var oeo in overrides) {
                    using DbCommand insert = Command(connection, tx, @"
                        INSERT INTO overrideexposureorderitem (targetid, ""order"", action, referenceIdx)
                        VALUES (@target, @order, @action, @ref)",
                        ("@target", targetRowId), ("@order", oeo.order), ("@action", oeo.action),
                        ("@ref", (object)oeo.referenceIdx ?? DBNull.Value));
                    insert.ExecuteNonQuery();
                }
                added.Add(name);
            }

            tx.Commit();
            string message = added.Count > 0
                ? $"Added {added.Count} target(s): {string.Join(", ", added)}"
                : "Nothing to add";
            return TsWriteResult.Ok(skipped > 0 ? $"{message} ({skipped} already present)" : message);
        }

        private static readonly string[] CopiedProjectColumns = {
            "minimumtime", "minimumaltitude", "maximumAltitude", "usecustomhorizon", "horizonoffset",
            "meridianwindow", "filterswitchfrequency", "ditherevery", "enablegrader", "flatsHandling",
            "smartexposureorder"
        };

        public static TsWriteResult CreateProjectOp(DbConnection connection, string profileId, CreateProjectPayload payload) {
            if (payload == null || string.IsNullOrWhiteSpace(payload.ProjectId) || string.IsNullOrWhiteSpace(payload.Name)) {
                return TsWriteResult.Fail("The new project needs an id and a name");
            }
            if (payload.Targets == null || payload.Targets.Count == 0) {
                return TsWriteResult.Fail("The new project needs at least one target");
            }
            foreach (NewTsTarget t in payload.Targets) {
                if (string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(t.Name)
                    || t.RaHours < 0 || t.RaHours >= 24 || t.DecDegrees < -90 || t.DecDegrees > 90) {
                    return TsWriteResult.Fail($"Target '{t.Name}' needs an id, a name and valid coordinates");
                }
            }

            using DbTransaction tx = connection.BeginTransaction();

            using (DbCommand exists = Command(connection, tx, "SELECT COUNT(*) FROM project WHERE guid = @guid",
                       ("@guid", payload.ProjectId))) {
                if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) > 0) {
                    tx.Rollback();
                    return TsWriteResult.Ok($"Project '{payload.Name}' already exists");
                }
            }

            // Settings and the stored profile id (TS's own spelling of it) from the source project.
            long sourceId;
            string storedProfileId;
            var settings = new Dictionary<string, object>();
            using (DbCommand read = Command(connection, tx,
                "SELECT Id, profileId, " + string.Join(", ", CopiedProjectColumns)
                + " FROM project WHERE guid = @guid AND lower(profileId) = lower(@profileId)",
                ("@guid", payload.SettingsFromProjectId), ("@profileId", profileId)))
            using (DbDataReader row = read.ExecuteReader()) {
                if (!row.Read()) {
                    tx.Rollback();
                    return TsWriteResult.Fail("The project to copy settings from is no longer in Target Scheduler");
                }
                sourceId = row.GetInt64(0);
                storedProfileId = Text(row, 1);
                for (int i = 0; i < CopiedProjectColumns.Length; i++) {
                    settings[CopiedProjectColumns[i]] = row.IsDBNull(i + 2) ? DBNull.Value : row.GetValue(i + 2);
                }
            }

            // Every plan needs an existing exposure template on this profile.
            var templates = new List<(long id, double? defaultExposure, NewTsPlan plan)>();
            foreach (NewTsPlan plan in payload.Plans ?? new List<NewTsPlan>()) {
                if (plan.Desired <= 0) continue;
                (long id, double? def)? found = null;
                using (DbCommand read = Command(connection, tx, @"
                    SELECT Id, defaultexposure FROM exposuretemplate
                    WHERE lower(profileId) = lower(@profileId)
                      AND (name = @name OR (@name IS NULL AND lower(filtername) = lower(@filter)))
                    ORDER BY Id LIMIT 1",
                    ("@profileId", profileId), ("@name", (object)plan.TemplateName ?? DBNull.Value), ("@filter", plan.Filter ?? "")))
                using (DbDataReader row = read.ExecuteReader()) {
                    if (row.Read()) found = (row.GetInt64(0), ToDouble(row, 1));
                }
                if (found == null && plan.TemplateName != null) {
                    using DbCommand read = Command(connection, tx, @"
                        SELECT Id, defaultexposure FROM exposuretemplate
                        WHERE lower(profileId) = lower(@profileId) AND lower(filtername) = lower(@filter)
                        ORDER BY Id LIMIT 1", ("@profileId", profileId), ("@filter", plan.Filter ?? ""));
                    using DbDataReader row = read.ExecuteReader();
                    if (row.Read()) found = (row.GetInt64(0), ToDouble(row, 1));
                }
                if (found == null) {
                    tx.Rollback();
                    return TsWriteResult.Fail($"No Target Scheduler exposure template for filter '{plan.Filter}'");
                }
                templates.Add((found.Value.id, found.Value.def, plan));
            }
            if (templates.Count == 0) {
                tx.Rollback();
                return TsWriteResult.Fail("The new project needs at least one exposure plan with a goal");
            }

            var columns = new List<string> { "profileId", "name", "description", "state", "priority", "createdate",
                "isMosaic", "guid" };
            columns.AddRange(CopiedProjectColumns);
            var values = new List<(string, object)> {
                ("@p_profileId", storedProfileId), ("@p_name", payload.Name.Trim()),
                ("@p_description", (object)payload.Description ?? DBNull.Value),
                ("@p_state", 0), ("@p_priority", 1), ("@p_createdate", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                ("@p_isMosaic", payload.Mosaic ? 1 : 0), ("@p_guid", payload.ProjectId)
            };
            foreach (string c in CopiedProjectColumns) values.Add(("@p_" + c, settings[c]));
            using (DbCommand insert = Command(connection, tx,
                $"INSERT INTO project ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select(c => "@p_" + c))})",
                values.ToArray())) {
                insert.ExecuteNonQuery();
            }
            long projectRowId;
            using (DbCommand id = Command(connection, tx, "SELECT last_insert_rowid()")) {
                projectRowId = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (DbCommand copy = Command(connection, tx,
                "INSERT INTO ruleweight (name, weight, projectid) SELECT name, weight, @new FROM ruleweight WHERE projectid = @src",
                ("@new", projectRowId), ("@src", sourceId))) {
                copy.ExecuteNonQuery();
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NewTsTarget t in payload.Targets) {
                string name = UniqueName(names, t.Name.Trim());
                names.Add(name);
                using (DbCommand insert = Command(connection, tx, @"
                    INSERT INTO target (name, active, ra, dec, epochcode, rotation, roi, projectid, guid)
                    VALUES (@name, 1, @ra, @dec, 2, @rotation, 100, @project, @guid)",
                    ("@name", name), ("@ra", t.RaHours), ("@dec", t.DecDegrees),
                    ("@rotation", (object)t.Rotation ?? 0.0), ("@project", projectRowId), ("@guid", t.Id))) {
                    insert.ExecuteNonQuery();
                }
                long targetRowId;
                using (DbCommand id = Command(connection, tx, "SELECT last_insert_rowid()")) {
                    targetRowId = Convert.ToInt64(id.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                foreach (var (templateId, defaultExposure, plan) in templates) {
                    // Matching the template's default keeps "use the template default" (-1), as TS does.
                    double exposure = plan.ExposureSeconds == null
                        || (defaultExposure != null && Math.Abs(plan.ExposureSeconds.Value - defaultExposure.Value) < 0.5)
                        ? -1 : plan.ExposureSeconds.Value;
                    using DbCommand insert = Command(connection, tx, @"
                        INSERT INTO exposureplan (profileId, exposure, desired, acquired, accepted, targetid,
                                                  exposureTemplateId, enabled, guid)
                        VALUES (@profile, @exposure, @desired, 0, 0, @target, @template, 1, @guid)",
                        ("@profile", storedProfileId), ("@exposure", exposure), ("@desired", plan.Desired),
                        ("@target", targetRowId), ("@template", templateId), ("@guid", Guid.NewGuid().ToString()));
                    insert.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return TsWriteResult.Ok($"Created Draft project '{payload.Name.Trim()}' with {payload.Targets.Count} target(s) "
                                    + $"and {templates.Count} exposure plan(s) each");
        }

        /// <summary>"Panel 5", then "Panel 5 (2)" if taken, as TS itself names copies apart.</summary>
        private static string UniqueName(HashSet<string> taken, string name) {
            if (!taken.Contains(name)) return name;
            for (int i = 2; ; i++) {
                string candidate = $"{name} ({i})";
                if (!taken.Contains(candidate)) return candidate;
            }
        }

        private static DbCommand Command(DbConnection connection, DbTransaction tx, string sql,
                                         params (string name, object value)[] parameters) {
            DbCommand command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) {
                DbParameter p = command.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                command.Parameters.Add(p);
            }
            return command;
        }

        private static string Text(DbDataReader row, int i) =>
            row.IsDBNull(i) ? null : Convert.ToString(row.GetValue(i), CultureInfo.InvariantCulture);

        private static int ToInt(DbDataReader row, int i) =>
            row.IsDBNull(i) ? 0 : Convert.ToInt32(row.GetValue(i), CultureInfo.InvariantCulture);

        private static double? ToDouble(DbDataReader row, int i) =>
            row.IsDBNull(i) ? null : Convert.ToDouble(row.GetValue(i), CultureInfo.InvariantCulture);
    }
}
