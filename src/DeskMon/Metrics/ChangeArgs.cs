using System.Collections.Generic;
using System.ComponentModel;

namespace DeskMon.Metrics;

/// <summary>
/// One <see cref="PropertyChangedEventArgs"/> per property name, shared by
/// every row. The rows raise changes every tick, all day, and a fresh args
/// object each time was steady garbage for a value WPF only reads the name
/// from - the args are immutable, so one per name is safe to hand out again.
/// </summary>
internal static class ChangeArgs
{
    // UI thread only: rows are bound, so they are only ever changed there,
    // and a plain dictionary needs no lock.
    private static readonly Dictionary<string, PropertyChangedEventArgs> ByName = new();

    // A null name is WPF's "everything changed"; a dictionary can't key on null.
    private static readonly PropertyChangedEventArgs All = new(null);

    public static PropertyChangedEventArgs For(string? name)
    {
        if (name is null)
            return All;

        if (!ByName.TryGetValue(name, out var args))
            ByName[name] = args = new PropertyChangedEventArgs(name);
        return args;
    }
}
