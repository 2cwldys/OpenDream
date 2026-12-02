using NUnit.Framework;
using OpenDreamRuntime;
using OpenDreamRuntime.Objects;

namespace Content.Tests;

[TestFixture]
public sealed class DreamVarStoreTest {
    // Built at run time, so a lookup never has the same string instance as the stored name
    private static string Name(int index) => "var" + index;

    [Test]
    public void KeepsEveryValueWhileGrowing() {
        var store = new DreamVarStore();

        // 60 variables: through every array size and into the dictionary
        for (var i = 0; i < 60; i++) {
            store.Set(Name(i), new DreamValue(i));

            for (var j = 0; j <= i; j++) {
                Assert.That(store.TryGetValue(Name(j), out var value), Is.True, $"var{j} after {i + 1} sets");
                Assert.That(value.MustGetValueAsFloat(), Is.EqualTo(j));
            }

            Assert.That(store.TryGetValue(Name(i + 1), out _), Is.False);
        }
    }

    [Test]
    public void ReplacesAValue() {
        var store = new DreamVarStore();

        store.Set("a", new DreamValue(1));
        store.Set("b", new DreamValue("text"));
        store.Set("a", new DreamValue(2));

        Assert.That(store.TryGetValue("a", out var a), Is.True);
        Assert.That(a.MustGetValueAsFloat(), Is.EqualTo(2));
        Assert.That(store.TryGetValue("b", out var b), Is.True);
        Assert.That(b.MustGetValueAsString(), Is.EqualTo("text"));
    }

    [Test]
    public void InitialValueTakesNoRoom() {
        var store = new DreamVarStore();
        var initial = new DreamValue(5);

        // Never changed, set to the initial value: nothing stored
        store.Set("a", new DreamValue(5), initial);
        Assert.That(store.TryGetValue("a", out _), Is.False);

        // Changed, then put back: stored, then gone again
        store.Set("a", new DreamValue(6), initial);
        Assert.That(store.TryGetValue("a", out var changed), Is.True);
        Assert.That(changed.MustGetValueAsFloat(), Is.EqualTo(6));
        store.Set("a", new DreamValue(5), initial);
        Assert.That(store.TryGetValue("a", out _), Is.False);

        // Text is compared by content, null with null
        store.Set("s", new DreamValue(new string("one".ToCharArray())), new DreamValue("one"));
        Assert.That(store.TryGetValue("s", out _), Is.False);
        store.Set("n", DreamValue.Null, DreamValue.Null);
        Assert.That(store.TryGetValue("n", out _), Is.False);

        // A different kind of value is not the initial value
        store.Set("n", new DreamValue(0), DreamValue.Null);
        Assert.That(store.TryGetValue("n", out var zero), Is.True);
        Assert.That(zero.MustGetValueAsFloat(), Is.EqualTo(0));
    }

    [Test]
    public void RemovingKeepsTheOthers() {
        var initial = new DreamValue(-1);

        // 20 variables stay in the array, 60 are in the dictionary
        foreach (var total in new[] { 20, 60 }) {
            var store = new DreamVarStore();
            for (var i = 0; i < total; i++)
                store.Set(Name(i), new DreamValue(i), initial);

            // Put every second one back to its initial value
            for (var i = 0; i < total; i += 2)
                store.Set(Name(i), new DreamValue(-1), initial);

            for (var i = 0; i < total; i++) {
                var found = store.TryGetValue(Name(i), out var value);
                Assert.That(found, Is.EqualTo(i % 2 == 1), $"var{i} of {total}");
                if (found)
                    Assert.That(value.MustGetValueAsFloat(), Is.EqualTo(i));
            }

            // And the rest, down to nothing; the store then takes new values again
            for (var i = 1; i < total; i += 2)
                store.Set(Name(i), new DreamValue(-1), initial);
            for (var i = 0; i < total; i++)
                Assert.That(store.TryGetValue(Name(i), out _), Is.False);

            store.Set("again", new DreamValue(7), initial);
            Assert.That(store.TryGetValue("again", out var again), Is.True);
            Assert.That(again.MustGetValueAsFloat(), Is.EqualTo(7));
        }
    }

    [Test]
    public void ReleaseAllEmptiesTheStore() {
        var store = new DreamVarStore();
        for (var i = 0; i < 10; i++)
            store.Set(Name(i), new DreamValue(i));

        store.ReleaseAll();

        for (var i = 0; i < 10; i++)
            Assert.That(store.TryGetValue(Name(i), out _), Is.False);

        store.Set("a", new DreamValue(1));
        Assert.That(store.TryGetValue("a", out _), Is.True);
    }
}
