namespace Recto.Services;

/// <summary>
/// The places Back and Forward go to, as in a browser: each jump leaves where it came from to go back to, and going
/// back leaves where it was to go forward to again, until the next jump.
/// </summary>
public sealed class NavigationHistory<T>(int capacity = 100) where T : struct
{
    // Stacks, newest last; the oldest place goes once the back stack is full.
    private readonly List<T> _back = [];
    private readonly List<T> _forward = [];
    private T? _searchLanding;

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    /// <summary>Records a jump from <paramref name="from"/>, which drops the places ahead.</summary>
    public void Record(T from)
    {
        EndSearch();
        _forward.Clear();
        if (_back.Count == capacity) _back.RemoveAt(0);
        _back.Add(from);
    }

    /// <summary>Stepping through hits without moving the view in between counts as one jump.</summary>
    public void JumpToSearchHit(T? from, Func<T?> jump, Func<T, T, bool> samePlace)
    {
        // In paged mode the jump removes the old row from the layout, so compare while it's still there.
        bool continuing = from is { } here && _searchLanding is { } landing && samePlace(here, landing);
        var to = jump();
        if (from is not { } start || to is not { } end || samePlace(start, end)) return;
        if (!continuing) Record(start);
        _searchLanding = end;
    }

    public void EndSearch() => _searchLanding = null;

    /// <summary>Forget places on deleted pages from both stacks when the document is reloaded.</summary>
    public void Reload(Predicate<T> removed)
    {
        EndSearch();
        _back.RemoveAll(removed);
        _forward.RemoveAll(removed);
    }

    /// <summary>Goes back from <paramref name="current"/>, which Forward then returns to.</summary>
    public bool TryGoBack(T current, out T place) => Step(_back, _forward, current, out place);

    /// <summary>Goes forward from <paramref name="current"/>, which Back then returns to.</summary>
    public bool TryGoForward(T current, out T place) => Step(_forward, _back, current, out place);

    public void Clear()
    {
        EndSearch();
        _back.Clear();
        _forward.Clear();
    }

    private bool Step(List<T> from, List<T> to, T current, out T place)
    {
        if (from.Count == 0)
        {
            place = default!;
            return false;
        }
        EndSearch();
        place = from[^1];
        from.RemoveAt(from.Count - 1);
        // Going back and forth moves places between the stacks, so neither grows past the capacity Record keeps.
        to.Add(current);
        return true;
    }
}
