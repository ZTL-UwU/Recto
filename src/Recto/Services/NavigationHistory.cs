namespace Recto.Services;

/// <summary>
/// The places Back and Forward go to, as in a browser: each jump leaves where it came from to go back to, and going
/// back leaves where it was to go forward to again, until the next jump.
/// </summary>
public sealed class NavigationHistory<T>(int capacity = 100)
{
    // Stacks, newest last; the oldest place goes once the back stack is full.
    private readonly List<T> _back = [];
    private readonly List<T> _forward = [];

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>Records a jump from <paramref name="from"/>, which drops the places ahead.</summary>
    public void Record(T from)
    {
        _forward.Clear();
        if (_back.Count == capacity) _back.RemoveAt(0);
        _back.Add(from);
    }

    /// <summary>Goes back from <paramref name="current"/>, which Forward then returns to.</summary>
    public bool TryGoBack(T current, out T place) => Step(_back, _forward, current, out place);

    /// <summary>Goes forward from <paramref name="current"/>, which Back then returns to.</summary>
    public bool TryGoForward(T current, out T place) => Step(_forward, _back, current, out place);

    public void Clear()
    {
        _back.Clear();
        _forward.Clear();
    }

    private static bool Step(List<T> from, List<T> to, T current, out T place)
    {
        if (from.Count == 0)
        {
            place = default!;
            return false;
        }
        place = from[^1];
        from.RemoveAt(from.Count - 1);
        // Going back and forth moves places between the stacks, so neither grows past the capacity Record keeps.
        to.Add(current);
        return true;
    }
}
