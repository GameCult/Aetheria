using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using MessagePack;
using CultMath;
using static CultMath.math;
using Random = CultMath.Random;
using float2 = CultMath.float2;

public static class Extensions
{
    public static bool IsImplementationOf(this Type baseType, Type interfaceType)
    {
        return baseType.GetInterfaces().Any(interfaceType.Equals);
    }

    // A string hash that is the same in every process and runtime, for seeding: string.GetHashCode is randomized per
    // process on .NET Core. Folds the UTF-8 bytes through CultMath's PCG hash from the FNV-1a offset basis.
    public static uint StableHash(this string s)
    {
        uint h = 0x811C9DC5;
        foreach (var b in Encoding.UTF8.GetBytes(s)) h = pcg(h ^ b);
        return h;
    }

    // Every loadable type assignable to this one. An assembly whose dependencies are missing (a Unity plugin
    // referencing UnityEngine outside Unity) still yields the types that do load.
    // Read from parallel loaders (catalog validation, parallel tests), so the memo is concurrent.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Type[]> ChildClasses = new System.Collections.Concurrent.ConcurrentDictionary<Type, Type[]>();
    public static Type[] GetAllChildClasses(this Type type) => ChildClasses.GetOrAdd(type, t => AppDomain.CurrentDomain.GetAssemblies().SelectMany(assembly =>
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(x => x != null); }
    }).Where(t.IsAssignableFrom).ToArray());

    public static string SplitCamelCase(this string str) =>
        Regex.Replace(Regex.Replace(str, @"(\P{Ll})(\P{Ll}\p{Ll})", "$1 $2"), @"(\p{Ll})(\P{Ll})", "$1 $2");

    public static string FormatTypeName(this string typeName) =>
        (typeName.EndsWith("Data", StringComparison.InvariantCultureIgnoreCase)
            ? typeName.Substring(0, typeName.Length - 4)
            : typeName).SplitCamelCase();

    public static T MaxBy<T, U>(this IEnumerable<T> items, Func<T, U> selector) => items.Best(selector, 1);
    public static T MinBy<T, U>(this IEnumerable<T> items, Func<T, U> selector) => items.Best(selector, -1);

    private static T Best<T, U>(this IEnumerable<T> items, Func<T, U> selector, int sign)
    {
        using var e = items.GetEnumerator();
        if (!e.MoveNext()) throw new InvalidOperationException("Empty input sequence");
        var best = e.Current;
        var bestValue = selector(best);
        var comparer = Comparer<U>.Default;
        while (e.MoveNext())
        {
            var value = selector(e.Current);
            if (comparer.Compare(value, bestValue) * sign > 0)
            {
                best = e.Current;
                bestValue = value;
            }
        }
        return best;
    }

    public static T[] WeightedRandomElements<T>(this IEnumerable<T> collection, ref Random random, Func<T, float> weightFunction, int count)
    {
        var elements = collection as T[] ?? collection.ToArray();
        var weights = new Dictionary<T, float>(elements.Length);
        var totalWeight = 0f;
        foreach (var x in elements)
        {
            weights[x] = weightFunction(x);
            totalWeight += weights[x];
        }

        // Nothing can be drawn from a set whose weights all come to nothing. Returning an empty array says so,
        // where a full array of unset elements would read as "found these" and hand the caller nulls.
        if (totalWeight <= 0) return new T[0];

        var randomElements = new T[count];
        for (int i = 0; i < count; i++)
        {
            var targetWeight = random.NextFloat(totalWeight);
            var accumWeight = 0f;
            foreach (var x in elements)
            {
                accumWeight += weights[x];
                if (accumWeight > targetWeight)
                {
                    randomElements[i] = x;
                    break;
                }
            }
        }

        return randomElements;
    }
    
    // Thanks, https://stackoverflow.com/a/48599119
    public static bool ByteArrayCompare(ReadOnlySpan<byte> a1, ReadOnlySpan<byte> a2)
    {
        return a1.SequenceEqual(a2);
    }

    public static bool ByteEquals(this byte[] a, byte[] b) => ByteArrayCompare(a, b);

    public static char Arrow(this ItemRotation rot)
    {
        switch (rot)
        {
            case ItemRotation.None:
                return '\u2191';
            case ItemRotation.Clockwise:
                return '\u2192';
            case ItemRotation.Reversed:
                return '\u2193';
            case ItemRotation.CounterClockwise:
                return '\u2190';
            default:
                throw new ArgumentOutOfRangeException(nameof(rot), rot, null);
        }
    }

    public static float2 Direction(this ItemRotation rotation)
    {
        switch (rotation)
        {
            case ItemRotation.None:
                return float2(0, 1);
            case ItemRotation.CounterClockwise:
                return float2(-1, 0);
            case ItemRotation.Reversed:
                return float2(0, -1);
            case ItemRotation.Clockwise:
                return float2(1, 0);
            default:
                throw new ArgumentOutOfRangeException(nameof(rotation), rotation, null);
        }
    }

    public static float2 Rotate(this float2 v, ItemRotation rotation)
    {
        switch (rotation)
        {
            case ItemRotation.None:
                return v;
            case ItemRotation.CounterClockwise:
                return float2(-v.y, v.x);
            case ItemRotation.Reversed:
                return float2(-v.x, -v.y);
            case ItemRotation.Clockwise:
                return float2(v.y, -v.x);
            default:
                throw new ArgumentOutOfRangeException(nameof(rotation), rotation, null);
        }
    }

    private static Random? _random;
    //private static Random Random => (Random) (_random ??= new Random((uint) (DateTime.Now.Ticks%uint.MaxValue)));
    // public static T RandomElement<T>(this IEnumerable<T> enumerable) => enumerable.ElementAt(Random.NextInt(0, enumerable.Count()));
    public static float NextPowerDistribution(this ref Random random, float min, float max, float exp, float randexp) =>
        pow((pow(max, exp + 1) - pow(min, exp + 1)) * pow(random.NextFloat(), randexp) + pow(min, exp + 1), 1 / (exp + 1));
    // Box-Muller: two uniforms become a normal deviate. Used for part quality, where a manufacturer's mean is
    // its technology in a role and its deviation is quality control. Callers clamp to their own valid range.
    public static float NextGaussian(this ref Random random, float mean, float deviation)
    {
        var u1 = max(random.NextFloat(), 1e-6f);
        var u2 = random.NextFloat();
        return mean + deviation * sqrt(-2 * log(u1)) * cos(2 * PI * u2);
    }

    // NextGaussian truncated below mean + floorDeviations * deviation: draws until one clears that cutoff, at most 64 times,
    // then returns the cutoff itself. Exact for any reachable floor and bounded and deterministic per seed for an unreachable
    // one. A binned product's fills and assembly (ProductBin). Callers clamp, as with NextGaussian.
    public static float NextGaussianAbove(this ref Random random, float mean, float deviation, float floorDeviations)
    {
        var cutoff = mean + floorDeviations * deviation;
        for (var tries = 0; tries < 64; tries++)
        {
            var draw = random.NextGaussian(mean, deviation);
            if (draw >= cutoff) return draw;
        }

        return cutoff;
    }

    public static float NextUnbounded(this ref Random random) => 1 / (1 - random.NextFloat()) - 1;
    public static float NextUnbounded(this ref Random random, float bias, float power, float ceiling) => 1 / (1 - pow(min(random.NextFloat(), ceiling), 1 - pow(clamp(bias,0,.99f), 1 / power))) - 1;

    public static bool IsDefault<T>(this T value) where T : struct
    {
        bool isDefault = value.Equals(default(T));

        return isDefault;
    }
    
    public static bool IsNull<T, TU>(this KeyValuePair<T, TU> pair)
    {
        return pair.Equals(new KeyValuePair<T, TU>());
    }

    public static float Angle(this float2 from, float2 to)
    {
        var num = sqrt(lengthsq(from) * lengthsq(to));
        return num < 1.00000000362749E-15 ? 0.0f : acos(clamp(dot(from, to) / num, -1f, 1f)) * 57.29578f;
    }
}