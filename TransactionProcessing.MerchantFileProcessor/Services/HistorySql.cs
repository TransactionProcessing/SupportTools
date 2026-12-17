using Microsoft.Data.Sqlite;

namespace TransactionProcessing.MerchantFileProcessor.Services;

internal enum HistoryStatement
{
    CreateIdentity,
    InsertIdentity,
    CountTables,
    EnableIncrementalVacuum,
    DeleteLines,
    FindLines,
    DeleteFile,
    DeleteRun,
    FindExpiredFiles,
    DeleteExpiredRuns,
    ReadIdentity,
    IndexLines,
    FindEligibleFiles,
    FindEligibleRuns,
    ReadVacuumMode,
    VacuumPages,
    SearchHistory,
    ReadFileLines,
    CreateFiles,
    ReadFile,
    InsertFile,
    CreateLines,
    ReadLine,
    InsertLine,
    CreateRuns,
    ReadRun,
    InsertRun
}

internal static class HistorySql
{
    private static readonly IReadOnlyDictionary<HistoryStatement, Func<SqliteConnection, SqliteTransaction?, SqliteCommand>> Commands =
        new Dictionary<HistoryStatement, Func<SqliteConnection, SqliteTransaction?, SqliteCommand>>
        {
            [HistoryStatement.CreateIdentity] = (connection, transaction) => new SqliteCommand("CREATE TABLE IF NOT EXISTS HistoryArchiveIdentity (Id INTEGER PRIMARY KEY CHECK(Id = 1), Identity TEXT NOT NULL)", connection, transaction),
            [HistoryStatement.InsertIdentity] = (connection, transaction) => new SqliteCommand("INSERT OR IGNORE INTO HistoryArchiveIdentity VALUES (1, $identity)", connection, transaction),
            [HistoryStatement.CountTables] = (connection, transaction) => new SqliteCommand("SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%'", connection, transaction),
            [HistoryStatement.EnableIncrementalVacuum] = (connection, transaction) => new SqliteCommand("PRAGMA auto_vacuum = INCREMENTAL", connection, transaction),
            [HistoryStatement.DeleteLines] = (connection, transaction) => new SqliteCommand("DELETE FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", connection, transaction),
            [HistoryStatement.FindLines] = (connection, transaction) => new SqliteCommand("SELECT Id FROM FileSendRecordLineStatuses WHERE FileSendRecordId = $id", connection, transaction),
            [HistoryStatement.DeleteFile] = (connection, transaction) => new SqliteCommand("DELETE FROM FileSendRecords WHERE Id = $id", connection, transaction),
            [HistoryStatement.DeleteRun] = (connection, transaction) => new SqliteCommand("DELETE FROM MerchantRunRecords WHERE Id = $id", connection, transaction),
            [HistoryStatement.FindExpiredFiles] = (connection, transaction) => new SqliteCommand("SELECT Id FROM FileSendRecords WHERE utc_ticks(ProcessedUtc) <= $cutoff ORDER BY Id LIMIT $limit", connection, transaction),
            [HistoryStatement.DeleteExpiredRuns] = (connection, transaction) => new SqliteCommand("DELETE FROM MerchantRunRecords WHERE Id IN (SELECT Id FROM MerchantRunRecords WHERE utc_ticks(CompletedUtc) <= $cutoff ORDER BY Id LIMIT $limit)", connection, transaction),
            [HistoryStatement.ReadIdentity] = (connection, transaction) => new SqliteCommand("SELECT Identity FROM HistoryArchiveIdentity WHERE Id = 1", connection, transaction),
            [HistoryStatement.IndexLines] = (connection, transaction) => new SqliteCommand("CREATE INDEX IF NOT EXISTS IX_ArchiveLines_File ON FileSendRecordLineStatuses (FileSendRecordId, LineNumber)", connection, transaction),
            [HistoryStatement.FindEligibleFiles] = (connection, transaction) => new SqliteCommand("""
            SELECT f.Id FROM FileSendRecords f
            WHERE utc_ticks(f.ProcessedUtc) <= $cutoff AND utc_ticks(f.ScheduledRunUtc) < $today
              AND (f.Status <> 'Succeeded' OR (f.ProcessingCompleted = 1 AND EXISTS (
                SELECT 1 FROM MerchantRunRecords r WHERE r.MerchantId = f.MerchantId
                AND r.ScheduledRunUtc = f.ScheduledRunUtc AND r.Status = 'Succeeded')))
            ORDER BY f.Id LIMIT $limit
            """, connection, transaction),
            [HistoryStatement.FindEligibleRuns] = (connection, transaction) => new SqliteCommand("""
            SELECT r.Id FROM MerchantRunRecords r
            WHERE utc_ticks(r.CompletedUtc) <= $cutoff AND utc_ticks(r.ScheduledRunUtc) < $today
              AND NOT EXISTS (SELECT 1 FROM FileSendRecords f WHERE f.MerchantId = r.MerchantId
                AND f.ScheduledRunUtc = r.ScheduledRunUtc)
            ORDER BY r.Id LIMIT $limit
            """, connection, transaction),
            [HistoryStatement.ReadVacuumMode] = (connection, transaction) => new SqliteCommand("PRAGMA auto_vacuum", connection, transaction),
            [HistoryStatement.VacuumPages] = (connection, transaction) => new SqliteCommand("PRAGMA incremental_vacuum(128)", connection, transaction),
            [HistoryStatement.SearchHistory] = (connection, transaction) => new SqliteCommand("""
            SELECT Kind, Id, MerchantId, FileName, Status, Stamp, ErrorMessage FROM (
              SELECT 'File' Kind, Id, MerchantId, FileName, Status, utc_ticks(ProcessedUtc) Stamp, ErrorMessage FROM FileSendRecords
              UNION ALL
              SELECT 'Run', Id, MerchantId, NULL, Status, utc_ticks(CompletedUtc), ErrorMessage FROM MerchantRunRecords
            ) WHERE Stamp > $expiry AND ($merchant = '' OR MerchantId = $merchant)
              AND ($file = '' OR instr(lower(coalesce(FileName, '')), lower($file)) > 0)
              AND Stamp >= $from AND Stamp < $until
            ORDER BY Stamp DESC, Kind, Id DESC LIMIT 100 OFFSET $offset
            """, connection, transaction),
            [HistoryStatement.ReadFileLines] = (connection, transaction) => new SqliteCommand("""
            SELECT l.LineNumber, l.ProcessingStatus, l.TransactionId, l.RejectionReason, l.LineData
            FROM FileSendRecordLineStatuses l JOIN FileSendRecords f ON f.Id = l.FileSendRecordId
            WHERE f.Id = $id AND utc_ticks(f.ProcessedUtc) > $expiry ORDER BY l.LineNumber LIMIT 1000 OFFSET $offset
            """, connection, transaction),
            [HistoryStatement.CreateFiles] = (connection, transaction) => new SqliteCommand("""
            CREATE TABLE IF NOT EXISTS FileSendRecords (
              Id INTEGER PRIMARY KEY, RunId TEXT, MerchantId TEXT, EstateId TEXT, MerchantName TEXT,
              ContractId TEXT, ContractName TEXT, FileName TEXT, FileProfileId TEXT, Format TEXT,
              FileProcessorFileId TEXT, ScheduledRunUtc TEXT, FileContent TEXT, RecordCount INTEGER,
              TotalAmount TEXT, Status TEXT, ErrorMessage TEXT, ProcessingCompleted INTEGER,
              LastStatusCheckUtc TEXT, ProcessedUtc TEXT)
            """, connection, transaction),
            [HistoryStatement.ReadFile] = (connection, transaction) => new SqliteCommand("""
            SELECT Id, RunId, MerchantId, EstateId, MerchantName, ContractId, ContractName, FileName,
              FileProfileId, Format, FileProcessorFileId, ScheduledRunUtc, FileContent, RecordCount,
              TotalAmount, Status, ErrorMessage, ProcessingCompleted, LastStatusCheckUtc, ProcessedUtc
            FROM FileSendRecords WHERE Id = $id
            """, connection, transaction),
            [HistoryStatement.InsertFile] = (connection, transaction) => new SqliteCommand("""
            INSERT OR REPLACE INTO FileSendRecords
              (Id, RunId, MerchantId, EstateId, MerchantName, ContractId, ContractName, FileName,
               FileProfileId, Format, FileProcessorFileId, ScheduledRunUtc, FileContent, RecordCount,
               TotalAmount, Status, ErrorMessage, ProcessingCompleted, LastStatusCheckUtc, ProcessedUtc) VALUES
              ($Id, $RunId, $MerchantId, $EstateId, $MerchantName, $ContractId, $ContractName, $FileName,
               $FileProfileId, $Format, $FileProcessorFileId, $ScheduledRunUtc, $FileContent, $RecordCount,
               $TotalAmount, $Status, $ErrorMessage, $ProcessingCompleted, $LastStatusCheckUtc, $ProcessedUtc)
            """, connection, transaction),
            [HistoryStatement.CreateLines] = (connection, transaction) => new SqliteCommand("""
            CREATE TABLE IF NOT EXISTS FileSendRecordLineStatuses (
              Id INTEGER PRIMARY KEY, FileSendRecordId INTEGER NOT NULL REFERENCES FileSendRecords(Id) ON DELETE CASCADE,
              LineNumber INTEGER, LineData TEXT, ProcessingStatus TEXT, RejectionReason TEXT,
              TransactionId TEXT, UpdatedUtc TEXT)
            """, connection, transaction),
            [HistoryStatement.ReadLine] = (connection, transaction) => new SqliteCommand("""
            SELECT Id, FileSendRecordId, LineNumber, LineData, ProcessingStatus, RejectionReason, TransactionId, UpdatedUtc
            FROM FileSendRecordLineStatuses WHERE Id = $id
            """, connection, transaction),
            [HistoryStatement.InsertLine] = (connection, transaction) => new SqliteCommand("""
            INSERT OR REPLACE INTO FileSendRecordLineStatuses
              (Id, FileSendRecordId, LineNumber, LineData, ProcessingStatus, RejectionReason, TransactionId, UpdatedUtc) VALUES
              ($Id, $FileSendRecordId, $LineNumber, $LineData, $ProcessingStatus, $RejectionReason, $TransactionId, $UpdatedUtc)
            """, connection, transaction),
            [HistoryStatement.CreateRuns] = (connection, transaction) => new SqliteCommand("""
            CREATE TABLE IF NOT EXISTS MerchantRunRecords (
              Id INTEGER PRIMARY KEY, RunId TEXT, MerchantId TEXT, MerchantName TEXT,
              ScheduledRunUtc TEXT, Status TEXT, ErrorMessage TEXT, CompletedUtc TEXT)
            """, connection, transaction),
            [HistoryStatement.ReadRun] = (connection, transaction) => new SqliteCommand("""
            SELECT Id, RunId, MerchantId, MerchantName, ScheduledRunUtc, Status, ErrorMessage, CompletedUtc
            FROM MerchantRunRecords WHERE Id = $id
            """, connection, transaction),
            [HistoryStatement.InsertRun] = (connection, transaction) => new SqliteCommand("""
            INSERT OR REPLACE INTO MerchantRunRecords
              (Id, RunId, MerchantId, MerchantName, ScheduledRunUtc, Status, ErrorMessage, CompletedUtc) VALUES
              ($Id, $RunId, $MerchantId, $MerchantName, $ScheduledRunUtc, $Status, $ErrorMessage, $CompletedUtc)
            """, connection, transaction),
        };

    internal static SqliteCommand CreateCommand(HistoryStatement statement, SqliteConnection connection, SqliteTransaction? transaction) =>
        Commands[statement](connection, transaction);
}
