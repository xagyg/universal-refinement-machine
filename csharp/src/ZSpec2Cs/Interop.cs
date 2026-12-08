// Conversions between Z values and the values a C# implementation uses.
//   given-set elements  string
//   free-type constants string with the constant's name, or an enum member of that name
//   integers            long (int and the other integer types are accepted)
//   BOOL                bool
//   sets                HashSet<T> (any ISet<T> / IReadOnlySet<T>)
//   functions           Dictionary<K, V> (any IDictionary)
//   relations           HashSet<(A, B)>
//   sequences           List<T> (any IList / array)
//   tuples, maplets     ValueTuple (or Tuple)
using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ZSpec2Cs;

public static class Interop
{
    /// <summary>Convert an implementation's value to a Z value.</summary>
    public static object? FromClr(object? v, Func<string, string>? enumName = null, Func<object, ObjRef?>? objRef = null)
    {
        if (v != null && objRef?.Invoke(v) is { } r) return r;
        switch (v)
        {
            case null: return null;
            case ZSet or ZSeq or ZTuple: return v;
            case bool b: return b;
            case string s: return s;
            case char c: return c.ToString();
            case Enum e: return enumName != null ? enumName(e.ToString()) : e.ToString();
            case long l: return l;
            case int or short or sbyte or byte or ushort or uint: return Convert.ToInt64(v);
            case ulong ul: return (long)ul;
            case BigInteger bi: return (long)bi;
        }
        var t = v.GetType();
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return new ZTuple(FromClr(t.GetProperty("Key")!.GetValue(v), enumName, objRef)!, FromClr(t.GetProperty("Value")!.GetValue(v), enumName, objRef)!);
        if (v is ITuple tup)
            return new ZTuple(Enumerable.Range(0, tup.Length).Select(i => FromClr(tup[i], enumName, objRef)!).ToArray());
        if (v is IDictionary d)
        {
            var pairs = new List<object>();
            foreach (DictionaryEntry e in d) pairs.Add(new ZTuple(FromClr(e.Key, enumName, objRef)!, FromClr(e.Value, enumName, objRef)!));
            return new ZSet(pairs);
        }
        if (v is IEnumerable en)
        {
            var items = en.Cast<object?>().Select(x => FromClr(x, enumName, objRef)!);
            return IsSetType(t) ? new ZSet(items) : new ZSeq(items);
        }
        return v;
    }

    static bool IsSetType(Type t) =>
        t.GetInterfaces().Append(t).Any(i => i.IsGenericType &&
            (i.GetGenericTypeDefinition() == typeof(ISet<>) || i.GetGenericTypeDefinition() == typeof(IReadOnlySet<>)));

    /// <summary>Convert a Z value to the CLR type a parameter wants. zty (the evaluated Z
    /// type) decides between dictionaries and sets of pairs when the target says nothing.</summary>
    public static object? ToClr(object? v, Type target, object? zty = null)
    {
        if (v == null) return null;
        if (v is ObjRef r) return r.Obj;
        var under = Nullable.GetUnderlyingType(target);
        if (under != null) target = under;

        if (target == typeof(object))
            return Untyped(v, zty);
        if (target.IsEnum)
        {
            if (v is string s) return Enum.Parse(target, s, ignoreCase: true);
            throw new InvalidCastException($"cannot pass {Z.Show(v)} as {target.Name}");
        }
        if (target == typeof(string)) return v as string ?? Z.Show(v);
        if (target == typeof(bool)) return (bool)v;
        if (target == typeof(long) || target == typeof(int) || target == typeof(short) || target == typeof(byte)
            || target == typeof(uint) || target == typeof(ulong) || target == typeof(ushort) || target == typeof(sbyte)
            || target == typeof(BigInteger))
            return target == typeof(BigInteger) ? new BigInteger((long)v) : Convert.ChangeType(v, target);

        // tuples
        if (v is ZTuple zt && (typeof(ITuple).IsAssignableFrom(target)))
        {
            var args = target.GetGenericArguments();
            var parts = zt.Items.Select((x, i) => ToClr(x, i < args.Length ? args[i] : typeof(object),
                zty is CrossType ct && i < ct.Parts.Count ? ct.Parts[i] : null)).ToArray();
            return Activator.CreateInstance(target, parts);
        }

        if (target.IsArray)
        {
            var et = target.GetElementType()!;
            var items = Elements(v).Select(x => ToClr(x, et, ElementZType(zty))).ToList();
            var arr = Array.CreateInstance(et, items.Count);
            for (int i = 0; i < items.Count; i++) arr.SetValue(items[i], i);
            return arr;
        }

        if (target.IsGenericType)
        {
            var def = target.GetGenericTypeDefinition();
            var args = target.GetGenericArguments();
            if (args.Length == 2 && (def == typeof(Dictionary<,>) || def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>)))
            {
                var dict = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args))!;
                var (ka, kb) = zty is FunType ft ? (ft.A, ft.B) : ((object?)null, (object?)null);
                foreach (ZTuple p in Z.AsRel(v)) dict[ToClr(p[0], args[0], ka)!] = ToClr(p[1], args[1], kb);
                return dict;
            }
            if (args.Length == 1)
            {
                var et = args[0];
                var items = Elements(v).Select(x => ToClr(x, et, ElementZType(zty))).ToList();
                bool wantsSet = def == typeof(HashSet<>) || def == typeof(ISet<>) || def == typeof(IReadOnlySet<>)
                    || (v is ZSet && (def == typeof(IEnumerable<>) || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>)));
                var coll = Activator.CreateInstance((wantsSet ? typeof(HashSet<>) : typeof(List<>)).MakeGenericType(et))!;
                var add = coll.GetType().GetMethod("Add")!;
                foreach (var x in items) add.Invoke(coll, [x]);
                return coll;
            }
        }
        return v;
    }

    static IEnumerable<object> Elements(object v) => v switch
    {
        ZSeq s => s,
        ZSet s => s.Sorted(),
        _ => throw new InvalidCastException($"{Z.Show(v)} is not a collection"),
    };

    static object? ElementZType(object? zty) => zty switch
    {
        PowerType p => p.Base,
        SeqType s => s.Base,
        FunType f => new CrossType([f.A, f.B]),
        _ => null,
    };

    /// <summary>A plain C# value for an 'object' parameter, guided by the Z type.</summary>
    static object Untyped(object v, object? zty)
    {
        switch (v)
        {
            case ZSeq s:
                return s.Select(x => Untyped(x, ElementZType(zty))).ToList();
            case ZSet s when zty is FunType { IsRelation: false } ft:
            {
                var d = new Dictionary<object, object?>();
                foreach (ZTuple p in s) d[Untyped(p[0], ft.A)] = Untyped(p[1], ft.B);
                return d;
            }
            case ZSet s:
                return s.Select(x => Untyped(x, ElementZType(zty))).ToHashSet();
            case ZTuple { Count: 2 } t:
                return (Untyped(t[0], null), Untyped(t[1], null));
            case ZTuple t:
                return t.Items.Select(x => Untyped(x, null)).ToArray();
            default:
                return v;
        }
    }
}
