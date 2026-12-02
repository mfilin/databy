using System.Data;
using ClickHouse.Driver;
using Databy.Reports.Catalog;
using Databy.Reports.Export;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.ClickHouse;

/// <summary>
/// Потоковое выполнение обычного отчёта ClickHouse: QueryId, серверный таймаут,
/// KILL при отмене, построчная запись stage и предпросмотр.
/// </summary>
internal static class ClickHouseReportRunner
{
    public static async Task<ReportQueryResult> ExecuteAsync(ReportDefinition report,
        ConnectionSettings connection, IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken)
    {
        var timeoutSec = Math.Max(1, report.Routine.TimeoutSec);
        using var session = await ClickHouseSession.OpenAsync(connection, timeoutSec, cancellationToken);

        ClickHouseCommand command;
        try
        {
            command = await ClickHouseCommandBuilder.BuildAsync(
                session.Client, report, parameters, cancellationToken);
        }
        catch (ClickHouseServerException exception)
        {
            throw ClickHouseErrorMapper.Map(exception);
        }

        var formatter = new ClickHouseValueFormatter(session.Profile.TimeZone);
        var table = new DataTable();
        var staged = new TemporaryCsvStage();
        long rowCount = 0;

        try
        {
            await using var reader = await session.Client.ExecuteReaderAsync(
                command.Text, command.Parameters, session.CreateOptions(command.QueryId), cancellationToken);

            var count = reader.FieldCount;
            var names = new string[count];
            var typeNames = new string[count];
            for (var column = 0; column < count; column++)
            {
                names[column] = reader.GetName(column);
                typeNames[column] = reader.GetDataTypeName(column);
                table.Columns.Add(names[column], formatter.PreviewType(typeNames[column]));
            }

            await using (var writer = staged.OpenWriter())
            {
                ReportExportWriter.WriteCsvRecord(writer, names);
                while (await reader.ReadAsync(cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var stageValues = new string[count];
                    var previewValues = new object[count];
                    for (var column = 0; column < count; column++)
                    {
                        if (reader.IsDBNull(column))
                        {
                            stageValues[column] = ReportExportWriter.NullMarker;
                            previewValues[column] = DBNull.Value;
                            continue;
                        }

                        var value = reader.GetValue(column);
                        stageValues[column] = formatter.Format(typeNames[column], value);
                        previewValues[column] = formatter.ToPreviewValue(typeNames[column], value);
                    }

                    ReportExportWriter.WriteCsvRecord(writer, stageValues);
                    if (table.Rows.Count < PostgresReportQueryService.PreviewRowLimit)
                        table.Rows.Add(previewValues);
                    rowCount++;
                }
            }

            return new ReportQueryResult(new ReportPreview(table, rowCount), staged, rowCount);
        }
        catch (ClickHouseServerException exception) when (cancellationToken.IsCancellationRequested)
        {
            await session.KillAsync(command.QueryId);
            staged.Dispose();
            throw ClickHouseErrorMapper.Map(exception);
        }
        catch (ClickHouseServerException exception)
        {
            staged.Dispose();
            throw ClickHouseErrorMapper.Map(exception);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await session.KillAsync(command.QueryId);
            staged.Dispose();
            throw;
        }
        catch (OperationCanceledException exception)
        {
            await session.KillAsync(command.QueryId);
            staged.Dispose();
            throw new TimeoutException(
                $"Превышено время ожидания ответа ClickHouse (отчёт '{report.Code}')", exception);
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }
}
