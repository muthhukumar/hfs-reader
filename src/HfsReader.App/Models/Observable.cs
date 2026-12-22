using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace HfsReader.Models;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Raise(name); return true;
    }
}

public static class Format
{
    public static string Bytes(long n)
    {
        if (n < 1000) return n == 1 ? "1 byte" : $"{n} bytes";
        string[] u = ["KB", "MB", "GB", "TB"]; double v = n; int i = -1;
        do { v /= 1000; i++; } while (v >= 999.5 && i < u.Length - 1);
        return $"{v.ToString(v < 10 && i > 0 ? "0.0" : "0")} {u[i]}";
    }
    public static string Items(int n) => n == 1 ? "1 item" : $"{n:N0} items";
    public static string When(DateTime? utc)
    {
        if (utc == null) return "—";
        var d = utc.Value.ToLocalTime(); var today = DateTime.Today;
        return d.Date == today ? $"Today, {d:t}" : d.Date == today.AddDays(-1) ? $"Yesterday, {d:t}" : d.ToString("d MMM yyyy, ") + d.ToString("t");
    }
}
