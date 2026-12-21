using System.Data;
using Microsoft.Data.SqlClient;

public static class SettlementSqlReader
{
    public static async Task<IReadOnlyList<FeeProjection>> ReadFeesAsync(
        string connectionString, Guid estateId, Guid merchantId, Guid settlementId, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 15;
        command.CommandText = """
            SELECT f.TransactionId, f.ContractProductTransactionFeeId, f.CalculatedValue, f.IsSettled
            FROM dbo.merchantsettlementfee f
            INNER JOIN dbo.settlement s ON s.SettlementId = f.SettlementId
            WHERE s.EstateId = @estateId AND s.MerchantId = @merchantId
              AND f.MerchantId = @merchantId AND s.SettlementId = @settlementId;
            """;
        command.Parameters.Add("@estateId", SqlDbType.UniqueIdentifier).Value = estateId;
        command.Parameters.Add("@merchantId", SqlDbType.UniqueIdentifier).Value = merchantId;
        command.Parameters.Add("@settlementId", SqlDbType.UniqueIdentifier).Value = settlementId;
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<FeeProjection> rows = [];
        while (await reader.ReadAsync(ct))
            rows.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2), reader.GetBoolean(3)));
        return rows;
    }

    public static async Task<SettlementTotals?> ReadAsync(
        string connectionString, Guid estateId, Guid merchantId, Guid settlementId, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 15;
        // Match the rows counted and summed by TransactionProcessor.GetSettlement.
        command.CommandText = """
            SELECT COUNT_BIG(*), COALESCE(SUM(CalculatedValue), 0)
            FROM dbo.uvwSettlements
            WHERE EstateId = @estateId AND MerchantId = @merchantId AND SettlementId = @settlementId
            HAVING COUNT_BIG(*) > 0;
            """;
        command.Parameters.Add("@estateId", SqlDbType.UniqueIdentifier).Value = estateId;
        command.Parameters.Add("@merchantId", SqlDbType.UniqueIdentifier).Value = merchantId;
        command.Parameters.Add("@settlementId", SqlDbType.UniqueIdentifier).Value = settlementId;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new SettlementTotals(reader.GetInt64(0), reader.GetDecimal(1), DateTimeOffset.UtcNow);
    }
}
