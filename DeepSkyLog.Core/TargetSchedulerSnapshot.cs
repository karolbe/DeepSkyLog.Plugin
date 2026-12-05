using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace DeepSkyLog.NINAPlugin {

    /// <summary>
    /// Wire contract for POST /api/v1/nina/target-scheduler: what Target Scheduler holds for one NINA
    /// profile. Projects, their targets (a mosaic's panels are targets of a project flagged
    /// <see cref="TsProject.Mosaic"/>), and each target's exposure plans with TS's own counts.
    ///
    /// <para>A full replacement, not a delta. The server should treat the projects in it as the
    /// complete current list for <see cref="ProfileId"/>, so a project deleted in TS disappears.</para>
    /// </summary>
    public class TargetSchedulerSnapshot {

        [JsonProperty("clientVersion")]
        public string ClientVersion { get; set; }

        [JsonProperty("sentAt")]
        public long SentAt { get; set; }

        /// <summary>NINA profile id. TS keys everything by it; one profile is usually one rig.</summary>
        [JsonProperty("profileId")]
        public string ProfileId { get; set; }

        [JsonProperty("profileName")]
        public string ProfileName { get; set; }

        /// <summary>TS database schema version (PRAGMA user_version) the snapshot was read from.</summary>
        [JsonProperty("schemaVersion")]
        public int SchemaVersion { get; set; }

        /// <summary>
        /// Whether the user lets DeepSkyLog change Target Scheduler from this rig. Off by default;
        /// the web app only offers changes towards Target Scheduler while it is on.
        /// </summary>
        [JsonProperty("writesEnabled")]
        public bool WritesEnabled { get; set; }

        /// <summary>
        /// The optics NINA frames with on this rig, as in its active profile and camera. Target
        /// Scheduler mosaics come from NINA's Framing Assistant, which sizes panels from exactly
        /// these, so DeepSkyLog uses them to draw and extend mosaics. Null until known.
        /// </summary>
        [JsonProperty("optics")]
        public TsOptics Optics { get; set; }

        [JsonProperty("projects")]
        public List<TsProject> Projects { get; set; } = new();

        /// <summary>
        /// Every exposure template on the profile, used or not: what a new project's plans can be
        /// made from. Templates carry the filter, gain, binning and so on TS shoots with.
        /// </summary>
        [JsonProperty("templates")]
        public List<TsTemplate> Templates { get; set; } = new();
    }

    public class TsTemplate {

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("filter")]
        public string Filter { get; set; }

        [JsonProperty("defaultExposure")]
        public double? DefaultExposure { get; set; }
    }

    public class TsOptics {

        [JsonProperty("focalLengthMm")]
        public double? FocalLengthMm { get; set; }

        [JsonProperty("pixelSizeUm")]
        public double? PixelSizeUm { get; set; }

        /// <summary>Sensor size in pixels; only known once the camera has been connected.</summary>
        [JsonProperty("widthPx")]
        public int? WidthPx { get; set; }

        [JsonProperty("heightPx")]
        public int? HeightPx { get; set; }
    }

    public class TsProject {

        /// <summary>TS's own GUID, stable across TS profile export/import. Null only on a row TS never backfilled.</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>TS's row id, for matching a project whose GUID is missing.</summary>
        [JsonProperty("localId")]
        public long LocalId { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("description")]
        public string Description { get; set; }

        /// <summary>DRAFT, ACTIVE, INACTIVE or CLOSED. Only ACTIVE projects are scheduled.</summary>
        [JsonProperty("state")]
        public string State { get; set; }

        /// <summary>LOW, NORMAL or HIGH.</summary>
        [JsonProperty("priority")]
        public string Priority { get; set; }

        [JsonProperty("mosaic")]
        public bool Mosaic { get; set; }

        /// <summary>
        /// When on, TS only counts graded frames as accepted, so <see cref="TsExposurePlan.Accepted"/>
        /// can trail <see cref="TsExposurePlan.Acquired"/>. TS measures completion against accepted.
        /// </summary>
        [JsonProperty("graderEnabled")]
        public bool GraderEnabled { get; set; }

        [JsonProperty("createdAt")]
        public long? CreatedAt { get; set; }

        [JsonProperty("activatedAt")]
        public long? ActivatedAt { get; set; }

        [JsonProperty("deactivatedAt")]
        public long? DeactivatedAt { get; set; }

        [JsonProperty("minimumAltitude")]
        public double? MinimumAltitude { get; set; }

        [JsonProperty("targets")]
        public List<TsTarget> Targets { get; set; } = new();
    }

    public class TsTarget {

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("localId")]
        public long LocalId { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("active")]
        public bool Active { get; set; }

        /// <summary>Right ascension in decimal hours, as TS stores it.</summary>
        [JsonProperty("raHours")]
        public double? RaHours { get; set; }

        [JsonProperty("decDegrees")]
        public double? DecDegrees { get; set; }

        /// <summary>Position angle in degrees.</summary>
        [JsonProperty("rotation")]
        public double? Rotation { get; set; }

        /// <summary>Region of interest, percent of the sensor (1-100).</summary>
        [JsonProperty("roi")]
        public double? Roi { get; set; }

        [JsonProperty("exposurePlans")]
        public List<TsExposurePlan> ExposurePlans { get; set; } = new();
    }

    public class TsExposurePlan {

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("localId")]
        public long LocalId { get; set; }

        [JsonProperty("templateName")]
        public string TemplateName { get; set; }

        [JsonProperty("filter")]
        public string Filter { get; set; }

        /// <summary>Seconds. A plan left at "use the template default" is resolved to that default.</summary>
        [JsonProperty("exposureSeconds")]
        public double? ExposureSeconds { get; set; }

        [JsonProperty("desired")]
        public int Desired { get; set; }

        [JsonProperty("acquired")]
        public int Acquired { get; set; }

        [JsonProperty("accepted")]
        public int Accepted { get; set; }

        [JsonProperty("enabled")]
        public bool Enabled { get; set; }
    }

    /// <summary>
    /// Reads Target Scheduler's SQLite database (schedulerdb.sqlite). The TS author documents the
    /// database as open to outside reads and updates; this only ever reads.
    ///
    /// <para>Takes an already-open ADO.NET connection so the plugin can use the SQLite provider
    /// NINA ships while the tests use another. Only plain SQL, no provider specifics.</para>
    /// </summary>
    public static class TargetSchedulerReader {

        /// <summary>
        /// Oldest schema this understands: 22 added the GUID columns. Older means TS 4, or a TS 5
        /// that has not opened its database since upgrading; either way TS will migrate it.
        /// </summary>
        public const int MinSchemaVersion = 22;

        /// <summary>
        /// Newest schema checked against TS source. A newer one is still read, since TS
        /// migrations so far only ever added columns, but a failed read is then expected rather
        /// than a bug.
        /// </summary>
        public const int MaxKnownSchemaVersion = 23;

        private static readonly string[] States = { "DRAFT", "ACTIVE", "INACTIVE", "CLOSED" };
        private static readonly string[] Priorities = { "LOW", "NORMAL", "HIGH" };

        public static int ReadSchemaVersion(DbConnection connection) {
            using DbCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            return Convert.ToInt32(command.ExecuteScalar());
        }

        /// <summary>
        /// Everything TS holds for <paramref name="profileId"/>. Throws
        /// <see cref="NotSupportedException"/> on a schema older than <see cref="MinSchemaVersion"/>.
        /// </summary>
        public static TargetSchedulerSnapshot Read(DbConnection connection, string profileId) {
            int version = ReadSchemaVersion(connection);
            if (version < MinSchemaVersion) {
                throw new NotSupportedException(
                    $"Target Scheduler database schema v{version} is older than v{MinSchemaVersion}");
            }

            var snapshot = new TargetSchedulerSnapshot { ProfileId = profileId, SchemaVersion = version };
            var projects = new Dictionary<long, TsProject>();
            var targets = new Dictionary<long, TsTarget>();

            // profileId is a GUID string; compared case-insensitively since nothing guarantees
            // TS and NINA format it the same way.
            using (DbCommand command = Command(connection, profileId, @"
                SELECT Id, guid, name, description, state, priority, isMosaic, enablegrader,
                       createdate, activedate, inactivedate, minimumaltitude
                FROM project
                WHERE lower(profileId) = lower(@profileId)
                ORDER BY name, Id"))
            using (DbDataReader row = command.ExecuteReader()) {
                while (row.Read()) {
                    var project = new TsProject {
                        LocalId = row.GetInt64(0),
                        Id = Text(row, 1),
                        Name = Text(row, 2),
                        Description = Text(row, 3),
                        State = Lookup(States, Int(row, 4)),
                        Priority = Lookup(Priorities, Int(row, 5)),
                        Mosaic = Int(row, 6) == 1,
                        GraderEnabled = Int(row, 7) == 1,
                        CreatedAt = UnixSecondsToMillis(Long(row, 8)),
                        ActivatedAt = UnixSecondsToMillis(Long(row, 9)),
                        DeactivatedAt = UnixSecondsToMillis(Long(row, 10)),
                        MinimumAltitude = Double(row, 11)
                    };
                    projects[project.LocalId] = project;
                    snapshot.Projects.Add(project);
                }
            }

            using (DbCommand command = Command(connection, profileId, @"
                SELECT t.Id, t.guid, t.projectid, t.name, t.active, t.ra, t.dec, t.rotation, t.roi
                FROM target t
                JOIN project p ON p.Id = t.projectid
                WHERE lower(p.profileId) = lower(@profileId)
                ORDER BY t.name, t.Id"))
            using (DbDataReader row = command.ExecuteReader()) {
                while (row.Read()) {
                    long projectId = Long(row, 2) ?? -1;
                    if (!projects.TryGetValue(projectId, out TsProject project)) continue;

                    var target = new TsTarget {
                        LocalId = row.GetInt64(0),
                        Id = Text(row, 1),
                        Name = Text(row, 3),
                        Active = Int(row, 4) == 1,
                        RaHours = Double(row, 5),
                        DecDegrees = Double(row, 6),
                        Rotation = Double(row, 7),
                        Roi = Double(row, 8)
                    };
                    targets[target.LocalId] = target;
                    project.Targets.Add(target);
                }
            }

            // A plan's exposure of -1 (any negative, to be safe) means "use the template default".
            using (DbCommand command = Command(connection, profileId, @"
                SELECT ep.Id, ep.guid, ep.targetid, et.name, et.filtername,
                       CASE WHEN ep.exposure < 0 THEN et.defaultexposure ELSE ep.exposure END,
                       ep.desired, ep.acquired, ep.accepted, ep.enabled
                FROM exposureplan ep
                JOIN target t ON t.Id = ep.targetid
                JOIN project p ON p.Id = t.projectid
                LEFT JOIN exposuretemplate et ON et.Id = ep.exposureTemplateId
                WHERE lower(p.profileId) = lower(@profileId)
                ORDER BY ep.Id"))
            using (DbDataReader row = command.ExecuteReader()) {
                while (row.Read()) {
                    long targetId = Long(row, 2) ?? -1;
                    if (!targets.TryGetValue(targetId, out TsTarget target)) continue;

                    target.ExposurePlans.Add(new TsExposurePlan {
                        LocalId = row.GetInt64(0),
                        Id = Text(row, 1),
                        TemplateName = Text(row, 3),
                        Filter = Text(row, 4),
                        ExposureSeconds = Double(row, 5),
                        Desired = Int(row, 6) ?? 0,
                        Acquired = Int(row, 7) ?? 0,
                        Accepted = Int(row, 8) ?? 0,
                        // Added in v21 with DEFAULT 1; a null means a row from before that.
                        Enabled = (Int(row, 9) ?? 1) == 1
                    });
                }
            }

            using (DbCommand command = Command(connection, profileId, @"
                SELECT guid, name, filtername, defaultexposure
                FROM exposuretemplate
                WHERE lower(profileId) = lower(@profileId)
                ORDER BY name, Id"))
            using (DbDataReader row = command.ExecuteReader()) {
                while (row.Read()) {
                    snapshot.Templates.Add(new TsTemplate {
                        Id = Text(row, 0), Name = Text(row, 1), Filter = Text(row, 2), DefaultExposure = Double(row, 3)
                    });
                }
            }

            return snapshot;
        }

        /// <summary>
        /// A fingerprint of the content only, leaving out the send time and client version, so the
        /// plugin can skip an upload when nothing in TS has changed.
        /// </summary>
        public static string Fingerprint(TargetSchedulerSnapshot snapshot) {
            string json = JsonConvert.SerializeObject(new {
                snapshot.ProfileId, snapshot.ProfileName, snapshot.SchemaVersion, snapshot.WritesEnabled,
                snapshot.Optics, snapshot.Projects, snapshot.Templates
            });
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(json)));
        }

        private static DbCommand Command(DbConnection connection, string profileId, string sql) {
            DbCommand command = connection.CreateCommand();
            command.CommandText = sql;
            DbParameter parameter = command.CreateParameter();
            parameter.ParameterName = "@profileId";
            parameter.Value = profileId ?? string.Empty;
            command.Parameters.Add(parameter);
            return command;
        }

        // SQLite is loosely typed: a column declared INTEGER can hold a REAL or a string that
        // someone wrote by hand with a DB browser. Read through Convert, not the typed getters.

        private static string Text(DbDataReader row, int i) =>
            row.IsDBNull(i) ? null : Convert.ToString(row.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);

        private static long? Long(DbDataReader row, int i) {
            if (row.IsDBNull(i)) return null;
            try { return Convert.ToInt64(row.GetValue(i), System.Globalization.CultureInfo.InvariantCulture); } catch { return null; }
        }

        private static int? Int(DbDataReader row, int i) {
            long? value = Long(row, i);
            return value is >= int.MinValue and <= int.MaxValue ? (int)value.Value : null;
        }

        private static double? Double(DbDataReader row, int i) {
            if (row.IsDBNull(i)) return null;
            try { return Convert.ToDouble(row.GetValue(i), System.Globalization.CultureInfo.InvariantCulture); } catch { return null; }
        }

        private static string Lookup(string[] names, int? index) =>
            index is int i && i >= 0 && i < names.Length ? names[i] : null;

        /// <summary>TS stores dates as Unix seconds; the rest of the wire contract uses milliseconds. 0 means unset.</summary>
        private static long? UnixSecondsToMillis(long? seconds) =>
            seconds is long s && s > 0 ? s * 1000 : null;
    }
}
