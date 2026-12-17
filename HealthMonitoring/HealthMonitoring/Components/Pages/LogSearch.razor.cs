using System.Text.Json;
using HealthMonitoring.LogSearch;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace HealthMonitoring.Components.Pages;

public partial class LogSearch : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<FilterInput> _filters = [];
    private readonly List<String?> _cursors = [null];
    private String[] _services = [];
    private LogField[] _fields = [];
    private LogPage? _page;
    private LogAggregates? _aggregates;
    private LogQuery? _query;
    private String _range = "24", _service = "", _tenant = "", _correlation = "";
    private DateTime _from, _to;
    private Int32 _take = 20;
    private Boolean _busy, _summaryError;
    private Boolean _fieldDiscoveryFailed;
    private Int32 _discoveryVersion;
    private String? _validation, _error, _discoveryError, _exportMessage;

    private sealed class FilterInput
    {
        public String Field { get; set; } = "";
        public String Type { get; set; } = "string";
        public String Value { get; set; } = "";
    }

    protected override async Task OnInitializedAsync()
    {
        SetRange();
        await DiscoverAsync();
        await SearchAsync();
    }

    private void SetRange()
    {
        if (!Int32.TryParse(_range, out Int32 hours)) return;
        _to = DateTime.UtcNow;
        _from = _to.AddHours(-hours);
    }

    private void RangeChanged(ChangeEventArgs args)
    {
        _range = args.Value?.ToString() ?? "custom";
        SetRange();
    }

    private void UseCustomRange() => _range = "custom";

    private async Task DiscoverAsync()
    {
        _discoveryError = null;
        try { _services = (await Logs.GetServicesAsync(_lifetime.Token)).Services; }
        catch (Exception exception) when (IsServiceFailure(exception))
        { _discoveryError = "Service discovery is unavailable."; }
    }

    private async Task ServiceChangedAsync(ChangeEventArgs args)
    {
        _service = args.Value?.ToString() ?? "";
        await LoadFieldsAsync();
    }

    private async Task LoadFieldsAsync()
    {
        Int32 version = ++_discoveryVersion;
        _fields = [];
        _filters.Clear();
        _discoveryError = null;
        _fieldDiscoveryFailed = false;
        if (_service.Length == 0) return;
        try
        {
            LogFields response = await Logs.GetFieldsAsync(_service, _lifetime.Token);
            if (version != _discoveryVersion) return;
            _fields = response.Fields.Where(f => f.Types.Any(IsSupportedType)).ToArray();
        }
        catch (Exception exception) when (IsServiceFailure(exception))
        {
            if (version != _discoveryVersion) return;
            _fieldDiscoveryFailed = true;
            _discoveryError = "Structured field discovery is unavailable.";
        }
    }

    private Task RetryDiscoveryAsync() => _fieldDiscoveryFailed ? LoadFieldsAsync() : DiscoverAsync();

    private static Boolean IsSupportedType(String type) => type is "string" or "number" or "boolean";
    private IEnumerable<String> TypesFor(String field) =>
        _fields.FirstOrDefault(f => f.Name == field)?.Types.Where(IsSupportedType) ?? [];

    private void AddFilter()
    {
        if (_fields.Length == 0 || _filters.Count >= 10) return;
        FilterInput filter = new() { Field = _fields[0].Name };
        FieldChanged(filter);
        _filters.Add(filter);
    }

    private void FieldChanged(FilterInput filter)
    {
        filter.Type = TypesFor(filter.Field).FirstOrDefault() ?? "string";
        filter.Value = "";
    }

    private async Task ClearAsync()
    {
        _range = "24"; _service = ""; _tenant = ""; _correlation = "";
        _discoveryVersion++;
        _filters.Clear(); _fields = []; _discoveryError = null;
        SetRange();
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        if (_busy) return;
        _validation = null;
        if (!TryGuid(_tenant, out Guid? tenant) || !TryGuid(_correlation, out Guid? correlation))
        { _validation = "Tenant and correlation IDs must be valid GUIDs."; return; }
        LogQuery query = new(ToUtc(_from), ToUtc(_to), String.IsNullOrEmpty(_service) ? null : _service,
            tenant, correlation, _filters.Select(f => new LogFilter(f.Field, f.Type, f.Value)).ToArray());
        _validation = LogQueryValidation.Validate(query);
        if (_validation is not null) return;
        _query = query;
        _cursors.Clear(); _cursors.Add(null);
        _aggregates = null; _summaryError = false; _exportMessage = null;
        await LoadPageAsync(includeSummary: true);
    }

    private async Task LoadPageAsync(Boolean includeSummary = false)
    {
        if (_query is null) return;
        _busy = true; _error = null; _page = null;
        try
        {
            if (includeSummary)
            {
                Task summary = LoadSummaryAsync(_query);
                try { _page = await Logs.SearchAsync(_query, _take, _cursors[^1], _lifetime.Token); }
                finally { await summary; }
            }
            else _page = await Logs.SearchAsync(_query, _take, _cursors[^1], _lifetime.Token);
        }
        catch (Exception exception) when (IsServiceFailure(exception))
        { _error = "Log search is temporarily unavailable. Please try again."; }
        finally { _busy = false; }
    }

    private async Task LoadSummaryAsync(LogQuery query)
    {
        try { _aggregates = await Logs.AggregateAsync(query, _lifetime.Token); }
        catch (Exception exception) when (IsServiceFailure(exception)) { _summaryError = true; }
    }

    private async Task NextAsync()
    {
        if (_busy || String.IsNullOrEmpty(_page?.NextCursor)) return;
        _cursors.Add(_page.NextCursor);
        await LoadPageAsync();
    }

    private async Task PreviousAsync()
    {
        if (_busy || _cursors.Count <= 1) return;
        _cursors.RemoveAt(_cursors.Count - 1);
        await LoadPageAsync();
    }

    private async Task PageSizeChangedAsync(ChangeEventArgs args)
    {
        if (!Int32.TryParse(args.Value?.ToString(), out Int32 size) || size is not (10 or 20 or 50)) return;
        _take = size;
        _cursors.Clear(); _cursors.Add(null);
        await LoadPageAsync();
    }

    private Task RetryAsync() => LoadPageAsync(includeSummary: _aggregates is null);

    private async Task SearchCorrelationAsync(Guid id)
    {
        _correlation = id.ToString();
        await SearchAsync();
    }

    private async Task ExportAsync()
    {
        if (_query is null || _busy) return;
        _busy = true; _exportMessage = null;
        try
        {
            LogExport export = await Logs.ExportAsync(_query, 1000, _lifetime.Token);
            await JS.InvokeVoidAsync("logSearchDownload", _lifetime.Token, export.Data);
            _exportMessage = export.Truncated ? "Export truncated at 1,000 rows." : "Export complete.";
        }
        catch (Exception exception) when (IsServiceFailure(exception) || exception is JSException)
        { _exportMessage = "Export failed or exceeded the size limit. Narrow the search and try again."; }
        finally { _busy = false; }
    }

    private Int32 BarHeight(LogBucket bucket)
    {
        Int64 max = _aggregates?.ByTimeBucket.Select(b => b.Count).DefaultIfEmpty(1).Max() ?? 1;
        return max <= 0 ? 0 : (Int32)Math.Max(2, bucket.Count * 100 / max);
    }

    private IEnumerable<LogBucket> DisplayBuckets()
    {
        if (_aggregates is null || _query is null) yield break;
        Boolean hourly = _aggregates.TimeBucket == "hour";
        DateTimeOffset start = _query.FromUtc.ToUniversalTime();
        start = new DateTimeOffset(start.Year, start.Month, start.Day, hourly ? start.Hour : 0, 0, 0, TimeSpan.Zero);
        var counts = _aggregates.ByTimeBucket.ToDictionary(b => b.BucketStartUtc, b => b.Count);
        for (DateTimeOffset time = start; time < _query.ToUtc; time = hourly ? time.AddHours(1) : time.AddDays(1))
            yield return new LogBucket(time, counts.GetValueOrDefault(time));
    }

    private static DateTimeOffset ToUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    private static Boolean TryGuid(String value, out Guid? result)
    {
        result = null;
        if (String.IsNullOrWhiteSpace(value)) return true;
        if (!Guid.TryParse(value.Trim(), out Guid id)) return false;
        result = id; return true;
    }
    private static String PrettyJson(String value)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException) { return value; }
    }
    private static Boolean IsServiceFailure(Exception exception) =>
        exception is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException;

    public void Dispose() { _lifetime.Cancel(); _lifetime.Dispose(); }
}
