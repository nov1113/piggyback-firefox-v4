namespace Piggyback.Proxy;

/// <summary>In-memory buffer. The extension will copy records into IndexedDB.</summary>
public sealed class RecordStore
{
    private const int MaxRecords = 1000;
    private const long MaxTotalChars = 100_000_000;

    private readonly object _gate = new();
    private readonly LinkedList<TrafficRecord> _records = new();
    private long _sequence;
    private long _totalChars;

    public int Count { get { lock (_gate) return _records.Count; } }

    public void Add(TrafficRecord record)
    {
        lock (_gate)
        {
            record.Sequence = ++_sequence;
            _records.AddLast(record);
            _totalChars += Weight(record);

            while (_records.Count > 1 && (_records.Count > MaxRecords || _totalChars > MaxTotalChars))
            {
                _totalChars -= Weight(_records.First!.Value);
                _records.RemoveFirst();
            }
        }
    }

    public RecordPage Query(RecordQuery query)
    {
        var after = query.After ?? 0;
        var limit = Math.Clamp(query.Limit ?? 50, 1, 200);

        lock (_gate)
        {
            var page = _records
                .Where(r => r.Sequence > after && (query.TabId is null || r.TabId == query.TabId))
                .Take(limit)
                .ToList();

            return new RecordPage(page, page.Count > 0 ? page[^1].Sequence : after);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            _totalChars = 0;
        }
    }

    private static long Weight(TrafficRecord r) =>
        (r.RequestBody?.Content.Length ?? 0) + (r.ResponseBody?.Content.Length ?? 0);
}
