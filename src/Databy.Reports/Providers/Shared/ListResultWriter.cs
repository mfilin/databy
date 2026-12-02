using System.Data;
using Databy.Reports.Export;
using Databy.Reports.Input;
using Databy.Reports.Services;

namespace Databy.Reports.Providers.Shared;

/// <summary>
/// Запись результата отчёта по списку: слияние исходных строк с результатом БД,
/// stage-файл, предпросмотр и счётчики. Схема становится известна после первого
/// пакета, поэтому <see cref="Start"/> вызывается один раз.
/// </summary>
public sealed class ListResultWriter : IDisposable
{
    private readonly TemporaryCsvStage _stage = new();
    private readonly DataTable _table = new();
    private readonly int _previewLimit;
    private ResultMerger? _merger;
    private StreamWriter? _writer;
    private bool _completed;

    public ListResultWriter(int previewLimit) => _previewLimit = previewLimit;

    public bool SchemaKnown => _merger is not null;
    public long RowsWritten { get; private set; }

    /// <summary>Фиксирует схему результата и пишет заголовок stage.</summary>
    public void Start(IReadOnlyList<string> sourceColumns, IReadOnlyList<string> databaseColumns,
        string statusColumn)
    {
        if (_merger is not null)
            throw new InvalidOperationException("Схема результата уже задана");

        _merger = new ResultMerger(sourceColumns, databaseColumns);
        _writer = _stage.OpenWriter();
        ReportExportWriter.WriteCsvRecord(_writer, _merger.OutputColumns.Append(statusColumn));

        foreach (var column in sourceColumns) _table.Columns.Add(column, typeof(string));
        foreach (var column in _merger.OutputColumns.Skip(sourceColumns.Count))
            _table.Columns.Add(column, typeof(string));
        _table.Columns.Add(statusColumn, typeof(string));
    }

    public bool Matches(IReadOnlyList<string> databaseColumns) =>
        _merger?.Matches(databaseColumns)
        ?? throw new InvalidOperationException("Схема результата ещё не задана");

    /// <summary>Пишет строки пакета в stage и первые строки в предпросмотр.</summary>
    public void WriteBatch(BatchResult batch)
    {
        if (_merger is null || _writer is null)
            throw new InvalidOperationException("Схема результата ещё не задана");

        foreach (var values in _merger.Rows(batch))
        {
            ReportExportWriter.WriteCsvRecord(_writer, values);
            RowsWritten++;
            if (_table.Rows.Count < _previewLimit)
                _table.Rows.Add(values.Cast<object>().ToArray());
        }
    }

    /// <summary>Закрывает stage и передаёт его владение результату.</summary>
    public ReportQueryResult Complete()
    {
        CloseWriter();
        _completed = true;
        return new ReportQueryResult(new ReportPreview(_table, RowsWritten), _stage, RowsWritten);
    }

    public void Dispose()
    {
        CloseWriter();
        if (!_completed) _stage.Dispose();
    }

    private void CloseWriter()
    {
        _writer?.Flush();
        _writer?.Dispose();
        _writer = null;
    }
}
