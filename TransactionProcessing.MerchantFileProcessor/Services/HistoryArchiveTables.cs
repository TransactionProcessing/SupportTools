namespace TransactionProcessing.MerchantFileProcessor.Services;

internal sealed record ArchiveTable(string CreateSql, string SelectSql, string InsertSql);

internal static class HistoryArchiveTables
{
    internal static readonly ArchiveTable[] All =
    [
        new("""
            CREATE TABLE IF NOT EXISTS FileSendRecords (
              Id INTEGER PRIMARY KEY, RunId TEXT, MerchantId TEXT, EstateId TEXT, MerchantName TEXT,
              ContractId TEXT, ContractName TEXT, FileName TEXT, FileProfileId TEXT, Format TEXT,
              FileProcessorFileId TEXT, ScheduledRunUtc TEXT, FileContent TEXT, RecordCount INTEGER,
              TotalAmount TEXT, Status TEXT, ErrorMessage TEXT, ProcessingCompleted INTEGER,
              LastStatusCheckUtc TEXT, ProcessedUtc TEXT)
            """, """
            SELECT Id, RunId, MerchantId, EstateId, MerchantName, ContractId, ContractName, FileName,
              FileProfileId, Format, FileProcessorFileId, ScheduledRunUtc, FileContent, RecordCount,
              TotalAmount, Status, ErrorMessage, ProcessingCompleted, LastStatusCheckUtc, ProcessedUtc
            FROM FileSendRecords WHERE Id = $id
            """, """
            INSERT OR REPLACE INTO FileSendRecords
              (Id, RunId, MerchantId, EstateId, MerchantName, ContractId, ContractName, FileName,
               FileProfileId, Format, FileProcessorFileId, ScheduledRunUtc, FileContent, RecordCount,
               TotalAmount, Status, ErrorMessage, ProcessingCompleted, LastStatusCheckUtc, ProcessedUtc) VALUES
              ($Id, $RunId, $MerchantId, $EstateId, $MerchantName, $ContractId, $ContractName, $FileName,
               $FileProfileId, $Format, $FileProcessorFileId, $ScheduledRunUtc, $FileContent, $RecordCount,
               $TotalAmount, $Status, $ErrorMessage, $ProcessingCompleted, $LastStatusCheckUtc, $ProcessedUtc)
            """),
        new("""
            CREATE TABLE IF NOT EXISTS FileSendRecordLineStatuses (
              Id INTEGER PRIMARY KEY, FileSendRecordId INTEGER NOT NULL REFERENCES FileSendRecords(Id) ON DELETE CASCADE,
              LineNumber INTEGER, LineData TEXT, ProcessingStatus TEXT, RejectionReason TEXT,
              TransactionId TEXT, UpdatedUtc TEXT)
            """, """
            SELECT Id, FileSendRecordId, LineNumber, LineData, ProcessingStatus, RejectionReason, TransactionId, UpdatedUtc
            FROM FileSendRecordLineStatuses WHERE Id = $id
            """, """
            INSERT OR REPLACE INTO FileSendRecordLineStatuses
              (Id, FileSendRecordId, LineNumber, LineData, ProcessingStatus, RejectionReason, TransactionId, UpdatedUtc) VALUES
              ($Id, $FileSendRecordId, $LineNumber, $LineData, $ProcessingStatus, $RejectionReason, $TransactionId, $UpdatedUtc)
            """),
        new("""
            CREATE TABLE IF NOT EXISTS MerchantRunRecords (
              Id INTEGER PRIMARY KEY, RunId TEXT, MerchantId TEXT, MerchantName TEXT,
              ScheduledRunUtc TEXT, Status TEXT, ErrorMessage TEXT, CompletedUtc TEXT)
            """, """
            SELECT Id, RunId, MerchantId, MerchantName, ScheduledRunUtc, Status, ErrorMessage, CompletedUtc
            FROM MerchantRunRecords WHERE Id = $id
            """, """
            INSERT OR REPLACE INTO MerchantRunRecords
              (Id, RunId, MerchantId, MerchantName, ScheduledRunUtc, Status, ErrorMessage, CompletedUtc) VALUES
              ($Id, $RunId, $MerchantId, $MerchantName, $ScheduledRunUtc, $Status, $ErrorMessage, $CompletedUtc)
            """)
    ];
}
