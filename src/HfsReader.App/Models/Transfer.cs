namespace HfsReader.Models;

/// <summary>Progress of one running job, shown at the bottom of the window.</summary>
public sealed class Transfer(string title) : Observable
{
    private readonly CancellationTokenSource _cts = new(); private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private double _fraction; private string _detail = "Preparing…", _title = title; private long _last = -1000; private bool _indeterminate = true;
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public double Fraction { get => _fraction; private set => Set(ref _fraction, value); }
    public bool IsIndeterminate { get => _indeterminate; private set => Set(ref _indeterminate, value); }
    public CancellationToken Token => _cts.Token;
    public void Cancel() { Detail = "Stopping…"; _cts.Cancel(); }
    public void Report(long done, long total, bool force = false)
    {
        long now = _clock.ElapsedMilliseconds;
        if (!force && now - _last < 80) return;
        _last = now; if (_cts.IsCancellationRequested) return;
        IsIndeterminate = false; Fraction = total <= 0 ? 1 : Math.Min(1, (double)done / total);
        string rate = ""; double seconds = now / 1000.0;
        if (seconds > 2 && done > 1_000_000 && done < total) { double left = (total - done) / (done / seconds); rate = " · " + (left < 60 ? $"{Math.Ceiling(left)} s left" : left < 3600 ? $"{Math.Ceiling(left / 60)} min left" : $"{left / 3600:0.0} h left"); }
        Detail = $"{Format.Bytes(done)} of {Format.Bytes(total)}{rate}";
    }
    public void ReportSimple(string detail, double fraction) { IsIndeterminate = false; Fraction = fraction; Detail = detail; }
}
