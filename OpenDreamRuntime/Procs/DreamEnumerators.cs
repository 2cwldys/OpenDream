using System.Buffers;
using OpenDreamRuntime.Objects;
using OpenDreamRuntime.Objects.Types;

namespace OpenDreamRuntime.Procs;

/// <summary>
/// The snapshot a list loop walks (BYOND loops over a copy, so changes to the list during the loop don't affect it).
/// The copy is rented from a shared pool and handed back when the loop ends, instead of becoming garbage.
/// </summary>
internal static class LoopSnapshot {
    public static DreamValue[] Rent(IDreamList list, out int count) {
        var pool = ArrayPool<DreamValue>.Shared;
        var buffer = pool.Rent(Math.Max(list.GetLength(), 1));
        count = 0;
        foreach (var value in list.Enumerate()) {
            if (count == buffer.Length) {
                var bigger = pool.Rent(buffer.Length * 2);
                Array.Copy(buffer, bigger, count);
                pool.Return(buffer, clearArray: true);
                buffer = bigger;
            }

            buffer[count++] = value;
        }

        return buffer;
    }

    public static void Return(DreamValue[] buffer) {
        if (buffer.Length != 0)
            ArrayPool<DreamValue>.Shared.Return(buffer, clearArray: true);
    }
}

public interface IDreamValueEnumerator : IDisposable {
    /// <summary>
    /// Perform the next enumeration, used to advance the state of many types of loops.
    /// </summary>
    /// <param name="state">The proc state that is executing this</param>
    /// <param name="reference">The var to assign the output to</param>
    /// <param name="assocReference">The var to assign an associated value to, for use by key-value pair loops</param>
    /// <returns>Whether the enumeration succeeded or not</returns>
    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference);
}

/// <summary>
/// Enumerates a range of numbers with a given step
/// <code>for (var/i in 1 to 10 step 2)</code>
/// </summary>
internal sealed class DreamValueRangeEnumerator(float rangeStart, float rangeEnd, float step) : IDreamValueEnumerator {
    private float _current = rangeStart - step;

    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference) {
        _current += step;

        bool successful = (step > 0) ? _current <= rangeEnd : _current >= rangeEnd;
        if (successful) { // Only assign if it was successful
            state.AssignReference(reference, new DreamValue(_current));
            state.AssignReference(assocReference, DreamValue.Null);
        }

        return successful;
    }

    public void Dispose() { }
}

/// <summary>
/// Enumerates over an IEnumerable of DreamObjects, possibly filtering for a certain type
/// </summary>
internal sealed class DreamObjectEnumerator(IEnumerable<DreamObject> dreamObjects, TreeEntry? filterType = null) : IDreamValueEnumerator {
    private readonly IEnumerator<DreamObject> _dreamObjectEnumerator = dreamObjects.GetEnumerator();

    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference) {
        bool success = _dreamObjectEnumerator.MoveNext();

        while(success && _dreamObjectEnumerator.Current.Deleted) //skip over deleted
            success = _dreamObjectEnumerator.MoveNext();

        if (filterType != null) {
            while (success && (_dreamObjectEnumerator.Current.Deleted || !_dreamObjectEnumerator.Current.IsSubtypeOf(filterType))) {
                success = _dreamObjectEnumerator.MoveNext();
            }
        }

        // Assign regardless of success
        state.AssignReference(reference, success ? new DreamValue(_dreamObjectEnumerator.Current) : DreamValue.Null);
        state.AssignReference(assocReference, DreamValue.Null);
        return success;
    }

    public void Dispose() {
        _dreamObjectEnumerator.Dispose();
    }
}

/// <summary>
/// Enumerates over an array of DreamValues
/// <code>for (var/i in list(1, 2, 3))</code>
/// </summary>
internal sealed class DreamValueArrayEnumerator(DreamValue[] values, int count, Dictionary<DreamValue, DreamValue>? assocValues, bool pooled = false) : IDreamValueEnumerator {
    private int _current = -1;
    private bool _disposed;

    public DreamValueArrayEnumerator(DreamValue[] values, Dictionary<DreamValue, DreamValue>? assocValues) : this(values, values.Length, assocValues) { }

    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference) {
        _current++;

        bool success = _current < count;
        var value = success ? values[_current] : DreamValue.Null;

        // Assign regardless of success
        state.AssignReference(reference, value);
        if (assocReference != DreamReference.NoRef)
            state.AssignReference(assocReference, assocValues?.GetValueOrDefault(value, DreamValue.Null) ?? DreamValue.Null);
        return success;
    }

    public void Dispose() {
        if (_disposed)
            return;
        _disposed = true;

        for (int i = 0; i < count; i++)
            values[i].Dispose();
        if (assocValues != null)
            foreach (var assocValue in assocValues.Values)
                assocValue.Dispose();
        if (pooled)
            LoopSnapshot.Return(values);
    }
}

/// <summary>
/// Enumerates over an array of DreamValues, filtering for a certain type
/// <code>for (var/obj/item/I in contents)</code>
/// </summary>
internal sealed class FilteredDreamValueArrayEnumerator(DreamValue[] values, int count, Dictionary<DreamValue, DreamValue>? assocValues, TreeEntry filterType, bool pooled = false)
    : IDreamValueEnumerator {
    private int _current = -1;
    private bool _disposed;

    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference) {
        do {
            _current++;
            if (_current >= count) {
                state.AssignReference(reference, DreamValue.Null);
                state.AssignReference(assocReference, DreamValue.Null);
                return false;
            }

            DreamValue value = values[_current];
            if (value.TryGetValueAsDreamObject(out var dreamObject) && (dreamObject?.IsSubtypeOf(filterType) ?? false)) {
                state.AssignReference(reference, value);
                if (assocReference != DreamReference.NoRef)
                    state.AssignReference(assocReference, assocValues?.GetValueOrDefault(value, DreamValue.Null) ?? DreamValue.Null);
                value.Dispose();
                return true;
            } else {
                value.Dispose();
            }
        } while (true);
    }

    public void Dispose() {
        if (_disposed)
            return;
        _disposed = true;

        for (int i = _current + 1; i < count; i++)
            values[i].Dispose();

        if (assocValues != null)
            foreach (var assocValue in assocValues.Values)
                assocValue.Dispose();
        if (pooled)
            LoopSnapshot.Return(values);
    }
}

/// <summary>
/// Enumerates over all atoms in the world, possibly filtering for a certain type
/// <code>for (var/obj/item/I in world)</code>
/// </summary>
internal sealed class WorldContentsEnumerator(AtomManager atomManager, TreeEntry? filterType) : IDreamValueEnumerator {
    private readonly IEnumerator<DreamObjectAtom> _enumerator = atomManager.EnumerateAtoms(filterType).GetEnumerator();

    // Which proc walks the whole world, and how far: a "for(x in world)" is the costliest loop a game can write
    private static readonly ISawmill Sawmill = Logger.GetSawmill("opendream.worldloop");
    private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();
    private string? _proc;
    private int _yielded;

    public bool Enumerate(DMProcState state, DreamReference reference, DreamReference assocReference) {
        _proc ??= state.Proc.ToString();
        _yielded++;
        bool success = _enumerator.MoveNext();

        // Assign regardless of success
        state.AssignReference(reference, new DreamValue(_enumerator.Current));
        state.AssignReference(assocReference, DreamValue.Null);
        return success;
    }

    public void Dispose() {
        _enumerator.Dispose();
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_started);
        if (elapsed.TotalMilliseconds >= 50)
            Sawmill.Debug($"for(in world{(filterType == null ? "" : " as " + filterType.Path)}) in {_proc}: {_yielded} atoms, {elapsed.TotalMilliseconds:F0} ms from start to end");
    }
}
