using System.Data;
using System.Diagnostics;
using DBManager.Core;
using Microsoft.Data.SqlClient;

namespace DBManager.SqlServer;

/// <summary>One dedicated connection, so temp tables, SET options and transactions survive between runs.</summary>
internal sealed class SqlServerSession(SqlConnection connection) : IQuerySession
{
    private const string PlanColumn = "Microsoft SQL Server 2005 XML Showplan";
    private const int RowsPerDelivery = 1000;
    private static readonly TimeSpan DeliveryInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TsqlDialect Dialect = new();

    public string Database => connection.Database;
    public bool IsOpen => connection.State == ConnectionState.Open;
    public int SessionId { get; } = connection.ServerProcessId;

    public Task ChangeDatabaseAsync(string database, CancellationToken ct) => connection.ChangeDatabaseAsync(database, ct);

    public async Task<int> GetOpenTransactionCountAsync(CancellationToken ct)
    {
        if (!IsOpen) return 0;
        await using var cmd = new SqlCommand("SELECT @@TRANCOUNT", connection);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    // SqlClient reads large rows much faster synchronously, so the whole run happens on a background thread.
    public Task<RunSummary> ExecuteAsync(string script, QueryOptions options, IQuerySink sink, CancellationToken ct) =>
        Task.Run(() => Execute(script, options, sink, ct), CancellationToken.None);

    private RunSummary Execute(string script, QueryOptions options, IQuerySink sink, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var errors = 0;
        var resultIndex = 0;
        var cancelled = false;
        ScriptBatch? current = null;

        void OnInfo(object? sender, SqlInfoMessageEventArgs e)
        {
            foreach (SqlError error in e.Errors) Report(error);
        }

        void Report(SqlError error)
        {
            if (error.Class <= 10)
            {
                sink.OnMessage(new QueryMessage(MessageKind.Info, error.Message));
                return;
            }
            // Cancelling arrives as an error of its own; the summary already reports it.
            if (ct.IsCancellationRequested) return;
            errors++;
            // Inside a procedure the line number refers to the procedure, not to this script.
            var inProcedure = !string.IsNullOrEmpty(error.Procedure);
            int? line = inProcedure || error.LineNumber < 1 || current == null ? null : current.StartLine + error.LineNumber - 1;
            var place = inProcedure ? $", Procedure {error.Procedure}, Line {error.LineNumber}" : line != null ? $", Line {line}" : "";
            sink.OnMessage(new QueryMessage(MessageKind.Error, $"Msg {error.Number}, Level {error.Class}, State {error.State}{place}\r\n{error.Message}", line));
        }

        connection.InfoMessage += OnInfo;
        // Errors up to severity 16 then arrive in order with other messages, and the rest of the batch keeps running as in SSMS.
        connection.FireInfoMessageEventOnUserErrors = true;
        var planOption = options.Plan switch { PlanMode.Estimated => "SHOWPLAN_XML", PlanMode.Actual => "STATISTICS XML", _ => null };
        try
        {
            var batches = Dialect.Split(script);
            if (planOption != null) Set(planOption, true);
            foreach (var batch in batches)
            {
                current = batch;
                var repeat = options.Plan == PlanMode.Estimated ? 1 : batch.RepeatCount;
                for (var n = 0; n < repeat; n++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        RunBatch(batch.Text, options, sink, ref resultIndex, ct);
                    }
                    catch (SqlException ex) when (!ct.IsCancellationRequested)
                    {
                        foreach (SqlError error in ex.Errors) Report(error);
                        if (!IsOpen)
                        {
                            sink.OnMessage(new QueryMessage(MessageKind.Error, "The connection was lost. Temp tables and open transactions are gone. Run again to reconnect."));
                            return new RunSummary(false, errors, watch.Elapsed);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is SqlException or OperationCanceledException or InvalidOperationException)
        {
            cancelled = true;
        }
        catch (FormatException ex)
        {
            errors++;
            sink.OnMessage(new QueryMessage(MessageKind.Error, ex.Message));
        }
        finally
        {
            current = null;
            if (planOption != null && IsOpen) Set(planOption, false);
            connection.FireInfoMessageEventOnUserErrors = false;
            connection.InfoMessage -= OnInfo;
        }
        cancelled |= ct.IsCancellationRequested;
        return new RunSummary(cancelled, errors, watch.Elapsed);
    }

    private void Set(string option, bool on)
    {
        using var cmd = new SqlCommand($"SET {option} {(on ? "ON" : "OFF")}", connection);
        cmd.ExecuteNonQuery();
    }

    private void RunBatch(string sql, QueryOptions options, IQuerySink sink, ref int resultIndex, CancellationToken ct)
    {
        using var cmd = new SqlCommand(sql, connection) { CommandTimeout = options.TimeoutSeconds };
        cmd.StatementCompleted += (_, e) =>
            sink.OnMessage(new QueryMessage(MessageKind.RowCount, e.RecordCount == 1 ? "(1 row affected)" : $"({e.RecordCount:N0} rows affected)"));
        using var registration = ct.Register(cmd.Cancel);
        using var reader = cmd.ExecuteReader();
        do
        {
            if (reader.FieldCount == 0) continue;
            if (reader.FieldCount == 1 && reader.GetName(0) == PlanColumn)
            {
                while (reader.Read()) sink.OnPlan(reader.GetString(0));
                continue;
            }
            ReadResult(reader, options.MaxRows, sink, resultIndex++, ct);
        }
        while (reader.NextResult());
        ct.ThrowIfCancellationRequested();
    }

    private static void ReadResult(SqlDataReader reader, int maxRows, IQuerySink sink, int index, CancellationToken ct)
    {
        var (columns, readers) = ResultReader.Describe(reader);
        sink.OnResultSet(index, columns);

        var buffer = new List<object?[]>(RowsPerDelivery);
        var sinceDelivery = Stopwatch.StartNew();
        long kept = 0;
        var truncated = false;
        try
        {
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (kept >= maxRows)
                {
                    // NextResult discards the rest. Cancelling instead would skip later statements in the batch.
                    truncated = true;
                    break;
                }
                var row = new object?[columns.Count];
                for (var i = 0; i < row.Length; i++) row[i] = readers[i](reader);
                buffer.Add(row);
                kept++;
                if (buffer.Count >= RowsPerDelivery || sinceDelivery.Elapsed > DeliveryInterval)
                {
                    sink.OnRows(index, buffer);
                    buffer = new List<object?[]>(RowsPerDelivery);
                    sinceDelivery.Restart();
                }
            }
        }
        finally
        {
            if (buffer.Count > 0) sink.OnRows(index, buffer);
            sink.OnResultSetEnd(index, kept, truncated);
        }
    }

    public async ValueTask DisposeAsync() => await connection.DisposeAsync();
}

internal static class ResultReader
{
    public static (List<ResultColumn> Columns, Func<SqlDataReader, object?>[] Readers) Describe(SqlDataReader reader)
    {
        var schema = reader.GetColumnSchema();
        var columns = new List<ResultColumn>();
        var readers = new Func<SqlDataReader, object?>[reader.FieldCount];
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var ordinal = i;
            var typeName = reader.GetDataTypeName(i);
            // CLR types (geography, hierarchyid) come back as db.sys.name.
            if (typeName.Contains('.')) typeName = typeName[(typeName.LastIndexOf('.') + 1)..];
            if (typeName is "geography" or "geometry" or "hierarchyid" || schema[i].UdtAssemblyQualifiedName is { Length: > 0 })
            {
                // Reading these as objects needs an extra library, so show the raw bytes.
                readers[i] = r => r.IsDBNull(ordinal) ? null : r.GetSqlBytes(ordinal).Value;
                columns.Add(new ResultColumn(reader.GetName(i), typeName, typeof(byte[])));
                continue;
            }
            // .NET decimals hold 28 digits and SQL Server allows 38.
            if (typeName is "decimal" or "numeric" && schema[i].NumericPrecision > 28)
                readers[i] = r => r.IsDBNull(ordinal) ? null : r.GetSqlDecimal(ordinal);
            else
                readers[i] = r => r.IsDBNull(ordinal) ? null : r.GetValue(ordinal);
            columns.Add(new ResultColumn(reader.GetName(i), typeName, reader.GetFieldType(i) ?? typeof(object)));
        }
        return (columns, readers);
    }
}
