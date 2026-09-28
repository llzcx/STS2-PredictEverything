using System;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Random;

namespace PredictEverything;

/// <summary>
/// Bridges the game's two RNG generations. Up to v0.107 an <see cref="Rng"/> was a seed plus a draw
/// counter, so "the generator k draws further on" was <c>new Rng(seed, counter + k)</c>. From v0.108
/// the generator keeps Xoshiro256** state reachable only through <c>ToSerializable()</c> /
/// <c>SerializableRng</c>, so the same position is a frozen snapshot plus k raw draws. Every
/// version-specific member is looked up once here; the rest of the mod only asks for a snapshot or
/// for an <see cref="Rng"/> sitting at a given counter, and never touches the live generator.
/// </summary>
public static class RngCompat
{
    /// <summary>
    /// A frozen copy of the generator's position. Deliberately never holds the game's <see cref="Rng"/>
    /// instance: prediction must not be able to advance the live stream.
    /// </summary>
    public sealed class Snapshot
    {
        internal readonly bool Legacy;
        internal readonly uint Seed;
        internal readonly int Counter;
        internal readonly object? Serializable;

        /// <summary>Draws already consumed when the snapshot was taken.</summary>
        public int Count => Counter;

        internal Snapshot(bool legacy, uint seed, int counter, object? serializable)
        {
            Legacy = legacy;
            Seed = seed;
            Counter = counter;
            Serializable = serializable;
        }
    }

    private static readonly MethodInfo? _toSerializable =
        typeof(Rng).GetMethod("ToSerializable", BindingFlags.Public | BindingFlags.Instance,
            null, Type.EmptyTypes, null);

    private static readonly ConstructorInfo? _fromSerializable = typeof(Rng).GetConstructors()
        .FirstOrDefault(c => c.GetParameters().Length == 1
            && c.GetParameters()[0].ParameterType.Name == "SerializableRng");

    private static readonly FieldInfo? _serializableCounter =
        _fromSerializable?.GetParameters()[0].ParameterType.GetField("counter");

    private static readonly ConstructorInfo? _legacyCtor =
        typeof(Rng).GetConstructor(new[] { typeof(uint), typeof(int) });

    private static readonly PropertyInfo? _legacyCounter = typeof(Rng).GetProperty("Counter");
    private static readonly PropertyInfo? _legacySeed = typeof(Rng).GetProperty("Seed");

    private static bool _logged;
    private static bool _warned;

    /// <summary>Whether the game uses the post-v0.108 generator, i.e. state snapshots.</summary>
    public static bool IsXoshiro => _toSerializable != null && _fromSerializable != null
        && _serializableCounter != null;

    private static bool HasLegacy => _legacyCtor != null && _legacyCounter != null;

    /// <summary>Read the current position without disturbing it.</summary>
    public static Snapshot Capture(Rng rng)
    {
        LogBackendOnce();
        try
        {
            if (IsXoshiro)
            {
                object serializable = _toSerializable!.Invoke(rng, null)!;
                return new Snapshot(false, 0u, ReadCounter(serializable), serializable);
            }
            if (HasLegacy)
                return new Snapshot(true, (uint)_legacySeed!.GetValue(rng)!,
                    (int)_legacyCounter!.GetValue(rng)!, null);
        }
        catch (Exception e)
        {
            Warn(e);
        }
        return new Snapshot(false, 0u, 0, null);
    }

    /// <summary>
    /// A fresh generator positioned at <paramref name="counter"/> draws, replaying what the game would
    /// draw from there. Every call is independent: nothing here can advance the game's own generator.
    /// </summary>
    public static Rng At(Snapshot snapshot, int counter)
    {
        try
        {
            if (snapshot.Serializable != null)
            {
                // The snapshot already sits at Count, so only the difference still has to be drawn.
                // One NextInt() is one Xoshiro step, which is what the old counter counted.
                var clone = (Rng)_fromSerializable!.Invoke(new[] { snapshot.Serializable })!;
                for (int i = snapshot.Count; i < counter; i++) clone.NextInt();
                return clone;
            }
            if (snapshot.Legacy)
                return (Rng)_legacyCtor!.Invoke(new object[] { snapshot.Seed, counter });
        }
        catch (Exception e)
        {
            Warn(e);
        }
        // Neither generation of the game's RNG API is present, so there is nothing to replay. Returning
        // null rather than constructing an Rng keeps this assembly free of any constructor token that
        // may not exist in the running game — a method containing one fails to JIT even on the branch
        // never taken. Callers run inside patch guards, so this degrades to "no predictions".
        return null!;
    }

    /// <summary>Draws consumed so far, for the offset model and for logs. -1 when unreadable.</summary>
    public static int Counter(Rng rng)
    {
        try
        {
            if (IsXoshiro)
                return ReadCounter(_toSerializable!.Invoke(rng, null)!);
            if (HasLegacy)
                return (int)_legacyCounter!.GetValue(rng)!;
        }
        catch (Exception e)
        {
            Warn(e);
        }
        return -1;
    }

    /// <summary>One-line description of the generator's position, for log prefixes.</summary>
    public static string Describe(Rng rng)
    {
        try
        {
            if (IsXoshiro)
                return $"counter={ReadCounter(_toSerializable!.Invoke(rng, null)!)}";
            if (HasLegacy)
                return $"seed={_legacySeed!.GetValue(rng)} counter={_legacyCounter!.GetValue(rng)}";
        }
        catch (Exception e)
        {
            Warn(e);
        }
        return "counter=?";
    }

    private static int ReadCounter(object serializable)
        => _serializableCounter!.GetValue(serializable) is int c ? c : 0;

    private static void LogBackendOnce()
    {
        if (_logged) return;
        _logged = true;
        string backend = IsXoshiro ? "xoshiro snapshot path"
            : HasLegacy ? "legacy seed+counter path"
            : "NO COMPATIBLE RNG API";
        ModLogger.Info($"RngCompat: using {backend}");
    }

    private static void Warn(Exception e)
    {
        if (_warned) return;
        _warned = true;
        ModLogger.Error("RngCompat reflection failed — predictions disabled", e);
    }
}
