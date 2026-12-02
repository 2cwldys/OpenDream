using System.Runtime.CompilerServices;

namespace OpenDreamRuntime.Objects;

/// <summary>
/// The variables an object has given a value of its own; every other variable reads from its type.
/// <para>
/// Most objects change only a handful, and a game has millions of objects (every turf is one). The pairs are kept
/// in one small array that is searched in order, about 300 bytes for a dozen variables where a Dictionary took
/// about 900. An object that changes many variables moves to a dictionary.
/// </para>
/// </summary>
public struct DreamVarStore {
    /// <summary>The most pairs kept in an array; one more moves the object to a dictionary.</summary>
    private const int MaxArrayEntries = 24;

    private struct Entry {
        public string? Name; // null: this slot and the ones after it are free
        public DreamValue Value;
    }

    // null (nothing set), Entry[] (filled from the start) or Dictionary<string, DreamValue>
    private object? _data;

    public readonly bool TryGetValue(string name, out DreamValue value) {
        var data = _data;

        if (data is Entry[] entries) {
            for (var i = 0; i < entries.Length; i++) {
                var entryName = entries[i].Name;
                if (entryName == null)
                    break;

                if (entryName == name) {
                    value = entries[i].Value;
                    return true;
                }
            }
        } else if (data != null) {
            return Unsafe.As<Dictionary<string, DreamValue>>(data).TryGetValue(name, out value);
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Stores a value, taking a reference to it and releasing the one it replaces.
    /// </summary>
    public void Set(string name, DreamValue value) {
        if (!TryReplace(name, value))
            Add(name, value);
    }

    /// <summary>
    /// Stores a value like <see cref="Set(string, DreamValue)"/>, except that a variable given its type's initial
    /// value has no value of its own afterwards: it reads the same either way, and takes no room.
    /// </summary>
    public void Set(string name, DreamValue value, in DreamValue initialValue) {
        if (value.IsSameConstant(initialValue)) {
            Remove(name);
            return;
        }

        if (!TryReplace(name, value))
            Add(name, value);
    }

    /// <summary>Forgets a variable's own value (releasing it), so it reads from the type again.</summary>
    private void Remove(string name) {
        var data = _data;

        if (data is Entry[] entries) {
            var found = -1;
            var count = 0;
            for (; count < entries.Length; count++) {
                var entryName = entries[count].Name;
                if (entryName == null)
                    break;
                if (found < 0 && entryName == name)
                    found = count;
            }

            if (found < 0)
                return;

            var removed = entries[found].Value;
            entries[found] = entries[count - 1];
            entries[count - 1] = default;
            count--;

            if (count == 0) {
                _data = null;
            } else if (entries.Length >= 8 && count * 4 <= entries.Length) {
                // Mostly empty now (variables set during start-up and put back): keep twice what is in use
                var smaller = new Entry[count * 2];
                Array.Copy(entries, smaller, count);
                _data = smaller;
            }

            // Last: releasing a value can delete an object, and its Del() may set variables here
            removed.DecRef();
        } else if (data != null) {
            var dictionary = Unsafe.As<Dictionary<string, DreamValue>>(data);
            if (dictionary.Remove(name, out var oldValue))
                oldValue.DecRef();
        }
    }

    /// <summary>Releases every value and forgets them all.</summary>
    public void ReleaseAll() {
        var data = _data;
        _data = null;

        if (data is Entry[] entries) {
            for (var i = 0; i < entries.Length; i++) {
                if (entries[i].Name == null)
                    break;

                entries[i].Value.DecRef();
            }
        } else if (data != null) {
            foreach (var value in Unsafe.As<Dictionary<string, DreamValue>>(data).Values)
                value.DecRef();
        }
    }

    private bool TryReplace(string name, DreamValue value) {
        var data = _data;

        if (data is Entry[] entries) {
            for (var i = 0; i < entries.Length; i++) {
                var entryName = entries[i].Name;
                if (entryName == null)
                    break;

                if (entryName == name) {
                    var oldValue = entries[i].Value;
                    value.IncRef();
                    entries[i].Value = value;
                    oldValue.DecRef();
                    return true;
                }
            }
        } else if (data != null) {
            var dictionary = Unsafe.As<Dictionary<string, DreamValue>>(data);
            if (dictionary.TryGetValue(name, out var oldValue)) {
                value.IncRef();
                dictionary[name] = value;
                oldValue.DecRef();
                return true;
            }
        }

        return false;
    }

    /// <summary>Adds a pair for a name that is not in the store yet.</summary>
    private void Add(string name, DreamValue value) {
        value.IncRef();

        switch (_data) {
            case null:
                var first = new Entry[2];
                first[0].Name = name;
                first[0].Value = value;
                _data = first;
                return;
            case Entry[] entries:
                var count = entries.Length;
                while (count > 0 && entries[count - 1].Name == null)
                    count--;

                if (count == entries.Length) {
                    if (count >= MaxArrayEntries) {
                        var moved = new Dictionary<string, DreamValue>(count * 2);
                        foreach (var entry in entries)
                            moved.Add(entry.Name!, entry.Value);

                        moved.Add(name, value);
                        _data = moved;
                        return;
                    }

                    // 2, 4, 8, 12, 16, 24: little room is left unused
                    var grown = new Entry[count < 4 ? count * 2 : count < 16 ? count + 4 : count + 8];
                    Array.Copy(entries, grown, count);
                    _data = entries = grown;
                }

                entries[count].Name = name;
                entries[count].Value = value;
                return;
            default:
                Unsafe.As<Dictionary<string, DreamValue>>(_data).Add(name, value);
                return;
        }
    }
}
