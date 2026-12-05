using Microsoft.Data.Sqlite;

namespace DeepSkyLog.Plugin.Tests {

    /// <summary>
    /// Target Scheduler's schema v23 (initial schema plus migrations 1-23) for the tables the
    /// plugin reads and writes, with the columns it ignores left in.
    /// </summary>
    internal static class TsTestDatabase {

        public static void CreateSchema(SqliteConnection db) {
            using var command = db.CreateCommand();
            command.CommandText = @"
                CREATE TABLE project (
                    Id INTEGER NOT NULL PRIMARY KEY, profileId TEXT NOT NULL, name TEXT NOT NULL,
                    description TEXT, state INTEGER, priority INTEGER, createdate INTEGER,
                    activedate INTEGER, inactivedate INTEGER, minimumtime INTEGER,
                    minimumaltitude REAL, usecustomhorizon INTEGER, horizonoffset REAL,
                    meridianwindow INTEGER, filterswitchfrequency INTEGER, ditherevery INTEGER,
                    enablegrader INTEGER, isMosaic INTEGER NOT NULL DEFAULT 0,
                    flatsHandling INTEGER NOT NULL DEFAULT 0, maximumAltitude REAL DEFAULT 0,
                    smartexposureorder INTEGER DEFAULT 0, guid TEXT);
                CREATE TABLE target (
                    Id INTEGER NOT NULL PRIMARY KEY, name TEXT NOT NULL, active INTEGER NOT NULL,
                    ra REAL, dec REAL, epochcode INTEGER NOT NULL, rotation REAL, roi REAL,
                    projectid INTEGER, unusedOEO TEXT, guid TEXT);
                CREATE TABLE exposureplan (
                    Id INTEGER NOT NULL PRIMARY KEY, profileId TEXT NOT NULL, exposure REAL NOT NULL,
                    desired INTEGER, acquired INTEGER, accepted INTEGER, targetid INTEGER,
                    exposureTemplateId INTEGER, enabled INTEGER DEFAULT 1, guid TEXT);
                CREATE TABLE exposuretemplate (
                    Id INTEGER NOT NULL PRIMARY KEY, profileId TEXT NOT NULL, name TEXT NOT NULL,
                    filtername TEXT NOT NULL, gain INTEGER, offset INTEGER, bin INTEGER,
                    readoutmode INTEGER, twilightlevel INTEGER, moonavoidanceenabled INTEGER,
                    moonavoidanceseparation REAL, moonavoidancewidth INTEGER, maximumhumidity REAL,
                    defaultexposure REAL DEFAULT 60, ditherevery INTEGER DEFAULT -1,
                    minutesOffset INTEGER DEFAULT 0, guid TEXT);
                CREATE TABLE overrideexposureorderitem (
                    Id INTEGER NOT NULL PRIMARY KEY, targetid INTEGER NOT NULL, ""order"" INTEGER NOT NULL,
                    action INTEGER NOT NULL, referenceIdx INTEGER);
                CREATE TABLE ruleweight (
                    Id INTEGER NOT NULL PRIMARY KEY, name TEXT NOT NULL, weight REAL NOT NULL, projectid INTEGER);
                PRAGMA user_version = 23;";
            command.ExecuteNonQuery();
        }
    }
}
