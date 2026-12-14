using AscNet.Logging;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace AscNet.Common.Util
{
    #pragma warning disable CS8618, CS8602 // Non-nullable field must contain a non-null value when exiting constructor. Consider declaring as nullable.
    public abstract class TableReader<TSelf, TScheme>
    {
        public List<TScheme> All { get; set; }
        protected abstract string FilePath { get; }
        private readonly Logger c = new(typeof(TableReader<TSelf, TScheme>), nameof(TableReader<TSelf, TScheme>), LogLevel.DEBUG, LogLevel.DEBUG);
        private static TSelf _instance;

        public static TSelf Instance
        {
            get
            {
                _instance ??= Activator.CreateInstance<TSelf>();
                // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
                if ((_instance as TableReader<TSelf, TScheme>).All == null)
                {
                    (_instance as TableReader<TSelf, TScheme>).Load();
                    (_instance as TableReader<TSelf, TScheme>).c.Debug($"{typeof(TSelf).Name} Excel Loaded From {(_instance as TableReader<TSelf, TScheme>).FilePath}");
                }

                return _instance;
            }
        }

        public abstract void Load();
    }

    public interface ITable
    {
        abstract static string File { get; }
    }

    public interface ITableRowParser<TSelf> : ITable where TSelf : ITableRowParser<TSelf>
    {
        abstract static int ResolveMember(string name, out bool isList);
        abstract static TSelf ParseRow(ReadOnlySpan<char> line, ReadOnlySpan<int> colMap, TableStringPool stringPool);
    }

    public interface ITableRowParserUtf8<TSelf> : ITableRowParser<TSelf> where TSelf : ITableRowParserUtf8<TSelf>
    {
        abstract static TSelf ParseRowUtf8(ReadOnlySpan<byte> line, ReadOnlySpan<int> colMap, TableStringPool stringPool, TableListPool listPool);
    }

    /// <summary>
    /// Thread-safe lock-free-read string interning pool supporting zero-allocation UTF-8 lookup on ASCII hits.
    /// Scoped to a TableReaderV2 CacheGeneration so ClearCache() releases all interned table strings.
    /// </summary>
    public sealed class TableStringPool
    {
        private readonly object _writeLock = new();
        private string?[] _buckets = new string?[4096];
        private int _count;

        private const int MaxInternLength = 48;

        public string Intern(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
                return string.Empty;
            if (value.Length > MaxInternLength)
                return value.ToString();

            int hash = HashChars(value);
            string?[] buckets = Volatile.Read(ref _buckets);
            int mask = buckets.Length - 1;
            int idx = hash & mask;

            while (true)
            {
                string? existing = Volatile.Read(ref buckets[idx]);
                if (existing is null)
                    break;
                if (existing.AsSpan().SequenceEqual(value))
                    return existing;
                idx = (idx + 1) & mask;
            }

            lock (_writeLock)
            {
                buckets = _buckets;
                mask = buckets.Length - 1;
                idx = hash & mask;
                while (true)
                {
                    string? existing = buckets[idx];
                    if (existing is null)
                    {
                        string created = value.ToString();
                        Volatile.Write(ref buckets[idx], created);
                        if (++_count * 3 >= buckets.Length * 2)
                            ResizeLocked();
                        return created;
                    }
                    if (existing.AsSpan().SequenceEqual(value))
                        return existing;
                    idx = (idx + 1) & mask;
                }
            }
        }

        public string InternUtf8(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty)
                return string.Empty;
            if (utf8.Length > MaxInternLength)
                return Encoding.UTF8.GetString(utf8);

            if (Ascii.IsValid(utf8))
                return InternAscii(utf8);

            // Non-ASCII UTF-8: decode on stack when small to avoid string allocation on hit.
            int maxChars = Encoding.UTF8.GetMaxCharCount(utf8.Length);
            if (maxChars <= 256)
            {
                Span<char> stackChars = stackalloc char[maxChars];
                int charCount = Encoding.UTF8.GetChars(utf8, stackChars);
                return Intern(stackChars[..charCount]);
            }

            char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
            try
            {
                int charCount = Encoding.UTF8.GetChars(utf8, rented);
                return Intern(rented.AsSpan(0, charCount));
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        private string InternAscii(ReadOnlySpan<byte> ascii)
        {
            int hash = HashAsciiBytes(ascii);
            string?[] buckets = Volatile.Read(ref _buckets);
            int mask = buckets.Length - 1;
            int idx = hash & mask;

            while (true)
            {
                string? existing = Volatile.Read(ref buckets[idx]);
                if (existing is null)
                    break;
                if (AsciiEquals(existing, ascii))
                    return existing;
                idx = (idx + 1) & mask;
            }

            lock (_writeLock)
            {
                buckets = _buckets;
                mask = buckets.Length - 1;
                idx = hash & mask;
                while (true)
                {
                    string? existing = buckets[idx];
                    if (existing is null)
                    {
                        string created = Encoding.ASCII.GetString(ascii);
                        Volatile.Write(ref buckets[idx], created);
                        if (++_count * 3 >= buckets.Length * 2)
                            ResizeLocked();
                        return created;
                    }
                    if (AsciiEquals(existing, ascii))
                        return existing;
                    idx = (idx + 1) & mask;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashChars(ReadOnlySpan<char> chars)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < chars.Length; i++)
                hash = (hash ^ chars[i]) * 16777619u;
            return (int)hash;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HashAsciiBytes(ReadOnlySpan<byte> bytes)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
                hash = (hash ^ bytes[i]) * 16777619u;
            return (int)hash;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool AsciiEquals(string existing, ReadOnlySpan<byte> ascii)
        {
            if (existing.Length != ascii.Length)
                return false;
            ref char cRef = ref MemoryMarshal.GetReference(existing.AsSpan());
            ref byte bRef = ref MemoryMarshal.GetReference(ascii);
            for (int i = 0; i < ascii.Length; i++)
            {
                if (Unsafe.Add(ref cRef, i) != Unsafe.Add(ref bRef, i))
                    return false;
            }
            return true;
        }

        private void ResizeLocked()
        {
            string?[] oldBuckets = _buckets;
            string?[] newBuckets = new string?[oldBuckets.Length * 2];
            int mask = newBuckets.Length - 1;

            for (int i = 0; i < oldBuckets.Length; i++)
            {
                string? entry = oldBuckets[i];
                if (entry is null)
                    continue;

                int idx = HashChars(entry.AsSpan()) & mask;
                while (newBuckets[idx] is not null)
                    idx = (idx + 1) & mask;
                newBuckets[idx] = entry;
            }

            Volatile.Write(ref _buckets, newBuckets);
        }
    }

    /// <summary>
    /// Per-table-load scratch and structural deduplication pool for read-only table row lists.
    /// Eliminates intermediate List growth and shares identical small lists across rows.
    /// </summary>
    public sealed class TableListPool
    {
        private const int MaxInternLength = 8;

        private sealed class IntListEntry
        {
            public readonly int Hash;
            public readonly List<int> List;
            public IntListEntry? Next;

            public IntListEntry(int hash, List<int> list, IntListEntry? next)
            {
                Hash = hash;
                List = list;
                Next = next;
            }
        }

        private sealed class StringListEntry
        {
            public readonly int Hash;
            public readonly List<string> List;
            public StringListEntry? Next;

            public StringListEntry(int hash, List<string> list, StringListEntry? next)
            {
                Hash = hash;
                List = list;
                Next = next;
            }
        }

        private IntListEntry?[] _intBuckets = new IntListEntry?[256];
        private int _intCount;
        private StringListEntry?[] _strBuckets = new StringListEntry?[128];
        private int _strCount;

        // Reusable scratch buffers (one per row list member, cleared and reused across rows).
        private List<int>[] _intScratch = Array.Empty<List<int>>();
        private List<double>[] _dblScratch = Array.Empty<List<double>>();
        private List<string>[] _strScratch = Array.Empty<List<string>>();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public List<int> GetIntScratch(int slot)
        {
            if (slot >= _intScratch.Length)
                GrowScratch(ref _intScratch, slot + 1);
            List<int> list = _intScratch[slot];
            list.Clear();
            return list;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public List<double> GetDoubleScratch(int slot)
        {
            if (slot >= _dblScratch.Length)
                GrowScratch(ref _dblScratch, slot + 1);
            List<double> list = _dblScratch[slot];
            list.Clear();
            return list;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public List<string> GetStringScratch(int slot)
        {
            if (slot >= _strScratch.Length)
                GrowScratch(ref _strScratch, slot + 1);
            List<string> list = _strScratch[slot];
            list.Clear();
            return list;
        }

        private static void GrowScratch<T>(ref List<T>[] array, int minSize)
        {
            int oldLen = array.Length;
            int newLen = Math.Max(minSize, Math.Max(4, oldLen * 2));
            Array.Resize(ref array, newLen);
            for (int i = oldLen; i < newLen; i++)
                array[i] = new List<T>(8);
        }

        public List<int> FinishIntList(List<int> scratch)
        {
            int count = scratch.Count;
            if (count == 0)
                return TableReaderV2.EmptyIntList;

            ReadOnlySpan<int> span = CollectionsMarshal.AsSpan(scratch);
            if (count > MaxInternLength)
            {
                List<int> exact = new(count);
                CollectionsMarshal.SetCount(exact, count);
                span.CopyTo(CollectionsMarshal.AsSpan(exact));
                return exact;
            }

            int hash = 17;
            for (int i = 0; i < count; i++)
                hash = unchecked(hash * 31 + span[i]);

            int idx = hash & (_intBuckets.Length - 1);
            for (IntListEntry? e = _intBuckets[idx]; e is not null; e = e.Next)
            {
                if (e.Hash == hash && CollectionsMarshal.AsSpan(e.List).SequenceEqual(span))
                    return e.List;
            }

            List<int> created = new(count);
            CollectionsMarshal.SetCount(created, count);
            span.CopyTo(CollectionsMarshal.AsSpan(created));

            _intBuckets[idx] = new IntListEntry(hash, created, _intBuckets[idx]);
            if (++_intCount > _intBuckets.Length)
                ResizeIntBuckets();
            return created;
        }

        public List<double> FinishDoubleList(List<double> scratch)
        {
            int count = scratch.Count;
            if (count == 0)
                return TableReaderV2.EmptyDoubleList;

            List<double> exact = new(count);
            CollectionsMarshal.SetCount(exact, count);
            CollectionsMarshal.AsSpan(scratch).CopyTo(CollectionsMarshal.AsSpan(exact));
            return exact;
        }

        public List<string> FinishStringList(List<string> scratch)
        {
            int count = scratch.Count;
            if (count == 0)
                return TableReaderV2.EmptyStringList;

            ReadOnlySpan<string> span = CollectionsMarshal.AsSpan(scratch);
            if (count > MaxInternLength)
            {
                List<string> exact = new(count);
                CollectionsMarshal.SetCount(exact, count);
                span.CopyTo(CollectionsMarshal.AsSpan(exact));
                return exact;
            }

            int hash = 17;
            for (int i = 0; i < count; i++)
                hash = unchecked(hash * 31 + RuntimeHelpers.GetHashCode(span[i]));

            int idx = hash & (_strBuckets.Length - 1);
            for (StringListEntry? e = _strBuckets[idx]; e is not null; e = e.Next)
            {
                if (e.Hash == hash && ReferenceSpanEqual(CollectionsMarshal.AsSpan(e.List), span))
                    return e.List;
            }

            List<string> created = new(count);
            CollectionsMarshal.SetCount(created, count);
            span.CopyTo(CollectionsMarshal.AsSpan(created));

            _strBuckets[idx] = new StringListEntry(hash, created, _strBuckets[idx]);
            if (++_strCount > _strBuckets.Length)
                ResizeStringBuckets();
            return created;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReferenceSpanEqual(ReadOnlySpan<string> a, ReadOnlySpan<string> b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!ReferenceEquals(a[i], b[i]))
                    return false;
            }
            return true;
        }

        private void ResizeIntBuckets()
        {
            IntListEntry?[] newBuckets = new IntListEntry?[_intBuckets.Length * 2];
            int mask = newBuckets.Length - 1;
            for (int i = 0; i < _intBuckets.Length; i++)
            {
                IntListEntry? e = _intBuckets[i];
                while (e is not null)
                {
                    IntListEntry? next = e.Next;
                    int idx = e.Hash & mask;
                    e.Next = newBuckets[idx];
                    newBuckets[idx] = e;
                    e = next;
                }
            }
            _intBuckets = newBuckets;
        }

        private void ResizeStringBuckets()
        {
            StringListEntry?[] newBuckets = new StringListEntry?[_strBuckets.Length * 2];
            int mask = newBuckets.Length - 1;
            for (int i = 0; i < _strBuckets.Length; i++)
            {
                StringListEntry? e = _strBuckets[i];
                while (e is not null)
                {
                    StringListEntry? next = e.Next;
                    int idx = e.Hash & mask;
                    e.Next = newBuckets[idx];
                    newBuckets[idx] = e;
                    e = next;
                }
            }
            _strBuckets = newBuckets;
        }
    }

    public static class TableReaderV2
    {
        public static readonly List<int> EmptyIntList = new(0);
        public static readonly List<double> EmptyDoubleList = new(0);
        public static readonly List<string> EmptyStringList = new(0);

        private delegate int ResolveMemberDelegate(string name, out bool isList);
        private delegate T ParseRowDelegate<out T>(ReadOnlySpan<char> line, ReadOnlySpan<int> colMap, TableStringPool stringPool);
        private delegate T ParseRowUtf8Delegate<out T>(ReadOnlySpan<byte> line, ReadOnlySpan<int> colMap, TableStringPool stringPool, TableListPool listPool);

        private abstract record RowParser<T> where T : ITable
        {
            public sealed record GeneratedUtf8(
                ResolveMemberDelegate ResolveMember,
                ParseRowUtf8Delegate<T> ParseRowUtf8) : RowParser<T>;

            public sealed record Generated(
                ResolveMemberDelegate ResolveMember,
                ParseRowDelegate<T> ParseRow) : RowParser<T>;

            public sealed record Reflection : RowParser<T>
            {
                public static readonly Reflection Instance = new();
            }
        }

        private static class ParserCache<T> where T : ITable
        {
            public static readonly RowParser<T> Parser = CreateParser();

            private static RowParser<T> CreateParser()
            {
                Type utf8Interface = typeof(ITableRowParserUtf8<>).MakeGenericType(typeof(T));
                if (utf8Interface.IsAssignableFrom(typeof(T)))
                {
                    MethodInfo factory = typeof(TableReaderV2)
                        .GetMethod(nameof(CreateGeneratedUtf8Parser), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(typeof(T));
                    return (RowParser<T>)factory.Invoke(null, null)!;
                }

                Type targetInterface = typeof(ITableRowParser<>).MakeGenericType(typeof(T));
                if (targetInterface.IsAssignableFrom(typeof(T)))
                {
                    MethodInfo factory = typeof(TableReaderV2)
                        .GetMethod(nameof(CreateGeneratedParser), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(typeof(T));
                    return (RowParser<T>)factory.Invoke(null, null)!;
                }

                return RowParser<T>.Reflection.Instance;
            }
        }

        private static RowParser<T> CreateGeneratedUtf8Parser<T>()
            where T : ITableRowParserUtf8<T>
        {
            return new RowParser<T>.GeneratedUtf8(T.ResolveMember, T.ParseRowUtf8);
        }

        private static RowParser<T> CreateGeneratedParser<T>()
            where T : ITableRowParser<T>
        {
            return new RowParser<T>.Generated(T.ResolveMember, T.ParseRow);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ParseIntUtf8(ReadOnlySpan<byte> cell)
        {
            // Fast inline ASCII integer parse (handles 99.99% of TSV int cells with zero CultureInfo overhead).
            int len = cell.Length;
            if (len > 0 && len <= 10)
            {
                int i = 0;
                bool neg = false;
                byte first = cell[0];
                if (first == (byte)'-')
                {
                    neg = true;
                    i = 1;
                }
                else if (first == (byte)'+')
                {
                    i = 1;
                }

                if (i < len && len - i <= 9)
                {
                    int acc = 0;
                    bool ok = true;
                    for (; i < len; i++)
                    {
                        uint d = (uint)(cell[i] - (byte)'0');
                        if (d > 9u) { ok = false; break; }
                        acc = acc * 10 + (int)d;
                    }
                    if (ok)
                        return neg ? -acc : acc;
                }
            }

            if (Utf8Parser.TryParse(cell, out int value, out int consumed) && consumed == cell.Length)
                return value;

            return int.Parse(Encoding.UTF8.GetString(cell), NumberStyles.Integer, CultureInfo.InvariantCulture);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ParseDoubleUtf8(ReadOnlySpan<byte> cell)
        {
            if (Utf8Parser.TryParse(cell, out double value, out int consumed) && consumed == cell.Length)
                return value;

            return double.Parse(Encoding.UTF8.GetString(cell), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddIntCellUtf8(ref List<int>? scratch, ref int pendingEmpty, ReadOnlySpan<byte> cell, TableListPool listPool, int slot)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            int value = ParseIntUtf8(cell);
            scratch ??= listPool.GetIntScratch(slot);
            while (pendingEmpty > 0)
            {
                scratch.Add(0);
                pendingEmpty--;
            }
            scratch.Add(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddDoubleCellUtf8(ref List<double>? scratch, ref int pendingEmpty, ReadOnlySpan<byte> cell, TableListPool listPool, int slot)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            double value = ParseDoubleUtf8(cell);
            scratch ??= listPool.GetDoubleScratch(slot);
            while (pendingEmpty > 0)
            {
                scratch.Add(0d);
                pendingEmpty--;
            }
            scratch.Add(value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddStringCellUtf8(ref List<string>? scratch, ref int pendingEmpty, ReadOnlySpan<byte> cell, TableStringPool stringPool, TableListPool listPool, int slot)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            string value = stringPool.InternUtf8(cell);
            scratch ??= listPool.GetStringScratch(slot);
            while (pendingEmpty > 0)
            {
                scratch.Add(string.Empty);
                pendingEmpty--;
            }
            scratch.Add(value);
        }

        public static void AddIntCell(ref List<int>? list, ref int pendingEmpty, ReadOnlySpan<char> cell)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            int value = int.Parse(cell, NumberStyles.Integer, CultureInfo.InvariantCulture);
            list ??= new List<int>(pendingEmpty + 1);
            while (pendingEmpty > 0)
            {
                list.Add(0);
                pendingEmpty--;
            }
            list.Add(value);
        }

        public static void AddDoubleCell(ref List<double>? list, ref int pendingEmpty, ReadOnlySpan<char> cell)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            double value = double.Parse(cell, NumberStyles.Float, CultureInfo.InvariantCulture);
            list ??= new List<double>(pendingEmpty + 1);
            while (pendingEmpty > 0)
            {
                list.Add(0d);
                pendingEmpty--;
            }
            list.Add(value);
        }

        public static void AddStringCell(ref List<string>? list, ref int pendingEmpty, ReadOnlySpan<char> cell, TableStringPool stringPool)
        {
            if (cell.IsEmpty)
            {
                pendingEmpty++;
                return;
            }

            string value = stringPool.Intern(cell);
            list ??= new List<string>(pendingEmpty + 1);
            while (pendingEmpty > 0)
            {
                list.Add(string.Empty);
                pendingEmpty--;
            }
            list.Add(value);
        }

        private sealed class CacheGeneration
        {
            public readonly ConcurrentDictionary<Type, object> Tables = new();
            public readonly ConcurrentDictionary<(Type TableType, string Region), object> RegionTables = new();
            public readonly ConcurrentDictionary<(Type TableType, string IndexName, Type KeyType), object> Indexes = new();
            public readonly ConcurrentDictionary<(Type TableType, string IndexName, Type KeyType), object> Lookups = new();
            public readonly ConcurrentDictionary<Type, object> ColdLoadGates = new();
            public readonly ConcurrentDictionary<(Type TableType, string Region), object> RegionColdLoadGates = new();
            public readonly TableStringPool SharedStringPool = new();
        }

        private sealed class TableSlotEntry<T>(CacheGeneration generation, List<T> rows)
        {
            public readonly CacheGeneration Generation = generation;
            public readonly List<T> Rows = rows;
        }

        private static class TableSlot<T> where T : ITable
        {
            public static TableSlotEntry<T>? Cached;
        }

        private sealed class DictSlotEntry<TDict>(CacheGeneration generation, string indexName, TDict dict)
        {
            public readonly CacheGeneration Generation = generation;
            public readonly string IndexName = indexName;
            public readonly TDict Dict = dict;
        }

        private static class IndexSlot<T, TKey> where T : ITable where TKey : notnull
        {
            public static DictSlotEntry<IReadOnlyDictionary<TKey, T>>? Primary;
            public static DictSlotEntry<IReadOnlyDictionary<TKey, T>>? Secondary;
        }

        private static class LookupSlot<T, TKey> where T : ITable where TKey : notnull
        {
            public static DictSlotEntry<IReadOnlyDictionary<TKey, IReadOnlyList<T>>>? Primary;
            public static DictSlotEntry<IReadOnlyDictionary<TKey, IReadOnlyList<T>>>? Secondary;
        }

        private static CacheGeneration currentGeneration = new();
        private static readonly Logger c = new(typeof(TableReaderV2), nameof(TableReaderV2), LogLevel.DEBUG, LogLevel.DEBUG);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<T> Parse<T>() where T : ITable
        {
            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            TableSlotEntry<T>? slot = Volatile.Read(ref TableSlot<T>.Cached);
            if (slot is not null && ReferenceEquals(slot.Generation, generation))
                return slot.Rows;

            return ParseSlow<T>(generation);
        }

        private static List<T> Parse<T>(CacheGeneration generation) where T : ITable
        {
            TableSlotEntry<T>? slot = Volatile.Read(ref TableSlot<T>.Cached);
            if (slot is not null && ReferenceEquals(slot.Generation, generation))
                return slot.Rows;

            return ParseSlow<T>(generation);
        }

        private static List<T> ParseSlow<T>(CacheGeneration generation) where T : ITable
        {
            if (generation.Tables.TryGetValue(typeof(T), out object? cached))
            {
                List<T> cachedRows = (List<T>)cached;
                Volatile.Write(ref TableSlot<T>.Cached, new TableSlotEntry<T>(generation, cachedRows));
                return cachedRows;
            }

            object gate = generation.ColdLoadGates.GetOrAdd(typeof(T), static _ => new object());
            lock (gate)
            {
                if (generation.Tables.TryGetValue(typeof(T), out cached))
                {
                    List<T> cachedRows = (List<T>)cached;
                    Volatile.Write(ref TableSlot<T>.Cached, new TableSlotEntry<T>(generation, cachedRows));
                    return cachedRows;
                }

                List<T> result = new();
                string? path = null;

                try
                {
                    path = JsonSnapshot.ResolvePath(T.File);
                    ReadRows(path, result, generation.SharedStringPool);
                    c.Debug($"{typeof(T).Name} Loaded From {path}");

                    generation.Tables.TryAdd(typeof(T), result);
                    Volatile.Write(ref TableSlot<T>.Cached, new TableSlotEntry<T>(generation, result));
                }
                catch (Exception ex)
                {
                    c.Error($"Failed to load {typeof(T).Name} from '{path ?? T.File}': {ex.GetType().Name}: {ex.Message}");
                }

                return result;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IReadOnlyDictionary<TKey, T> GetOrBuildIndex<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            var primary = Volatile.Read(ref IndexSlot<T, TKey>.Primary);
            if (primary is not null && ReferenceEquals(primary.Generation, generation)
                && (ReferenceEquals(primary.IndexName, indexName) || string.Equals(primary.IndexName, indexName, StringComparison.Ordinal)))
                return primary.Dict;

            var secondary = Volatile.Read(ref IndexSlot<T, TKey>.Secondary);
            if (secondary is not null && ReferenceEquals(secondary.Generation, generation)
                && (ReferenceEquals(secondary.IndexName, indexName) || string.Equals(secondary.IndexName, indexName, StringComparison.Ordinal)))
                return secondary.Dict;

            return GetOrBuildIndexSlow(generation, indexName, keySelector);
        }

        private static IReadOnlyDictionary<TKey, T> GetOrBuildIndexSlow<T, TKey>(
            CacheGeneration generation,
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (generation.Indexes.TryGetValue(cacheKey, out object? cached))
            {
                var found = (IReadOnlyDictionary<TKey, T>)cached;
                PublishIndexSlot<T, TKey>(generation, indexName, found);
                return found;
            }

            List<T> rows = Parse<T>(generation);
            Dictionary<TKey, T> index = new(rows.Count);
            for (int i = 0; i < rows.Count; i++)
                index.TryAdd(keySelector(rows[i]), rows[i]);

            if (!generation.Tables.ContainsKey(typeof(T)))
                return index;

            var stored = (IReadOnlyDictionary<TKey, T>)generation.Indexes.GetOrAdd(cacheKey, index);
            PublishIndexSlot<T, TKey>(generation, indexName, stored);
            return stored;
        }

        private static void PublishIndexSlot<T, TKey>(CacheGeneration generation, string indexName, IReadOnlyDictionary<TKey, T> dict)
            where T : ITable where TKey : notnull
        {
            var entry = new DictSlotEntry<IReadOnlyDictionary<TKey, T>>(generation, indexName, dict);
            var primary = Volatile.Read(ref IndexSlot<T, TKey>.Primary);
            if (primary is null || !ReferenceEquals(primary.Generation, generation))
                Volatile.Write(ref IndexSlot<T, TKey>.Primary, entry);
            else if (!string.Equals(primary.IndexName, indexName, StringComparison.Ordinal))
                Volatile.Write(ref IndexSlot<T, TKey>.Secondary, entry);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IReadOnlyDictionary<TKey, IReadOnlyList<T>> GetOrBuildLookup<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            var primary = Volatile.Read(ref LookupSlot<T, TKey>.Primary);
            if (primary is not null && ReferenceEquals(primary.Generation, generation)
                && (ReferenceEquals(primary.IndexName, indexName) || string.Equals(primary.IndexName, indexName, StringComparison.Ordinal)))
                return primary.Dict;

            var secondary = Volatile.Read(ref LookupSlot<T, TKey>.Secondary);
            if (secondary is not null && ReferenceEquals(secondary.Generation, generation)
                && (ReferenceEquals(secondary.IndexName, indexName) || string.Equals(secondary.IndexName, indexName, StringComparison.Ordinal)))
                return secondary.Dict;

            return GetOrBuildLookupSlow(generation, indexName, keySelector);
        }

        private static IReadOnlyDictionary<TKey, IReadOnlyList<T>> GetOrBuildLookupSlow<T, TKey>(
            CacheGeneration generation,
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (generation.Lookups.TryGetValue(cacheKey, out object? cached))
            {
                var found = (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)cached;
                PublishLookupSlot<T, TKey>(generation, indexName, found);
                return found;
            }

            List<T> rows = Parse<T>(generation);
            Dictionary<TKey, List<T>> grouped = new();
            for (int i = 0; i < rows.Count; i++)
            {
                T row = rows[i];
                TKey key = keySelector(row);
                ref List<T>? list = ref CollectionsMarshal.GetValueRefOrAddDefault(grouped, key, out bool exists);
                if (!exists)
                    list = new List<T>(2);
                list!.Add(row);
            }

            Dictionary<TKey, IReadOnlyList<T>> lookup = new(grouped.Count);
            foreach (KeyValuePair<TKey, List<T>> pair in grouped)
            {
                pair.Value.TrimExcess();
                lookup[pair.Key] = pair.Value;
            }

            if (!generation.Tables.ContainsKey(typeof(T)))
                return lookup;

            var stored = (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)generation.Lookups.GetOrAdd(cacheKey, lookup);
            PublishLookupSlot<T, TKey>(generation, indexName, stored);
            return stored;
        }

        private static void PublishLookupSlot<T, TKey>(CacheGeneration generation, string indexName, IReadOnlyDictionary<TKey, IReadOnlyList<T>> dict)
            where T : ITable where TKey : notnull
        {
            var entry = new DictSlotEntry<IReadOnlyDictionary<TKey, IReadOnlyList<T>>>(generation, indexName, dict);
            var primary = Volatile.Read(ref LookupSlot<T, TKey>.Primary);
            if (primary is null || !ReferenceEquals(primary.Generation, generation))
                Volatile.Write(ref LookupSlot<T, TKey>.Primary, entry);
            else if (!string.Equals(primary.IndexName, indexName, StringComparison.Ordinal))
                Volatile.Write(ref LookupSlot<T, TKey>.Secondary, entry);
        }

        public static void ClearCache()
        {
            Interlocked.Exchange(ref currentGeneration, new CacheGeneration());
        }

        /// <summary>
        /// The table as the given region's client has it: Resources/regions/&lt;region&gt;/&lt;T.File&gt; when that overlay exists
        /// (see Docs/development.md "Region tables"), else the shared table. EN and unknown regions always read the shared table.
        /// </summary>
        public static List<T> Parse<T>(string? region) where T : ITable
        {
            if (string.IsNullOrEmpty(region))
                return Parse<T>();

            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            var cacheKey = (typeof(T), region);
            if (generation.RegionTables.TryGetValue(cacheKey, out object? cached))
                return (List<T>)cached;

            object gate = generation.RegionColdLoadGates.GetOrAdd(cacheKey, static _ => new object());
            lock (gate)
            {
                if (generation.RegionTables.TryGetValue(cacheKey, out cached))
                    return (List<T>)cached;

                string overlay = JsonSnapshot.ResolvePath(Path.Combine("regions", region, T.File));
                if (!File.Exists(overlay))
                {
                    List<T> shared = Parse<T>(generation);
                    if (generation.Tables.ContainsKey(typeof(T)))
                        generation.RegionTables.TryAdd(cacheKey, shared);
                    return shared;
                }

                List<T> rows = new();
                ReadRows(overlay, rows, generation.SharedStringPool);
                c.Debug($"{typeof(T).Name} Loaded From {overlay}");
                generation.RegionTables.TryAdd(cacheKey, rows);
                return rows;
            }
        }

        private static void ReadRows<T>(string path, List<T> result, TableStringPool stringPool) where T : ITable
        {
            switch (ParserCache<T>.Parser)
            {
                case RowParser<T>.GeneratedUtf8 generatedUtf8:
                    ReadRowsUtf8(path, result, generatedUtf8, stringPool);
                    return;

                case RowParser<T>.Generated generated:
                {
                    using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
                    string? headerLine = reader.ReadLine();
                    if (headerLine is null)
                        throw new InvalidDataException("Table header line is missing.");

                    int[] colMap = BuildColumnMap(headerLine, generated.ResolveMember);
                    while (reader.ReadLine() is { Length: > 0 } dataLine)
                        result.Add(generated.ParseRow(dataLine.AsSpan(), colMap, stringPool));
                    return;
                }

                case RowParser<T>.Reflection:
                {
                    using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
                    string? headerLine = reader.ReadLine();
                    if (headerLine is null)
                        throw new InvalidDataException("Table header line is missing.");

                    ReadRowsReflection(headerLine, reader, result, stringPool);
                    return;
                }
            }
        }

        private static void ReadRowsUtf8<T>(string path, List<T> result, RowParser<T>.GeneratedUtf8 parser, TableStringPool stringPool) where T : ITable
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
            long fileLen = fs.Length;
            if (fileLen == 0)
                throw new InvalidDataException("Table header line is missing.");

            int length = checked((int)fileLen);
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int totalRead = 0;
                while (totalRead < length)
                {
                    int read = fs.Read(rented, totalRead, length - totalRead);
                    if (read == 0) break;
                    totalRead += read;
                }

                ReadOnlySpan<byte> data = rented.AsSpan(0, totalRead);
                // Strip UTF-8 BOM if present.
                if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                    data = data[3..];

                int headerEnd = data.IndexOf((byte)'\n');
                ReadOnlySpan<byte> headerBytes = headerEnd >= 0 ? data[..headerEnd] : data;
                if (headerBytes.Length > 0 && headerBytes[^1] == (byte)'\r')
                    headerBytes = headerBytes[..^1];

                string headerLine = Encoding.UTF8.GetString(headerBytes);
                int[] colMap = BuildColumnMap(headerLine, parser.ResolveMember);
                if (headerEnd < 0)
                    return;

                ReadOnlySpan<byte> body = data[(headerEnd + 1)..];
                if (body.IsEmpty)
                    return;

                // Pre-size result exactly using SIMD newline count to eliminate List<T> resizes and excess capacity.
                int lineCount = body.Count((byte)'\n') + (body[^1] == (byte)'\n' ? 0 : 1);
                if (result.Capacity < lineCount)
                    result.Capacity = lineCount;

                TableListPool listPool = new();
                ParseRowUtf8Delegate<T> parseRow = parser.ParseRowUtf8;

                int pos = 0;
                while (pos < body.Length)
                {
                    ReadOnlySpan<byte> remaining = body[pos..];
                    int nl = remaining.IndexOf((byte)'\n');
                    ReadOnlySpan<byte> line;
                    if (nl >= 0)
                    {
                        line = remaining[..nl];
                        pos += nl + 1;
                    }
                    else
                    {
                        line = remaining;
                        pos = body.Length;
                    }

                    if (line.Length > 0 && line[^1] == (byte)'\r')
                        line = line[..^1];

                    if (line.IsEmpty)
                        continue;

                    result.Add(parseRow(line, colMap, stringPool, listPool));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static int[] BuildColumnMap(string headerLine, ResolveMemberDelegate resolveMember)
        {
            string[] columnNames = headerLine.Split('\t');
            int[] colMap = new int[columnNames.Length];
            HashSet<int>? seenScalars = null;

            for (int i = 0; i < columnNames.Length; i++)
            {
                string head = columnNames[i];
                int bracketIdx = head.IndexOf('[');
                string name = bracketIdx >= 0 ? head[..bracketIdx] : head;
                int member = resolveMember(name, out bool isList);
                if (member >= 0 && !isList)
                {
                    seenScalars ??= new HashSet<int>();
                    if (!seenScalars.Add(member))
                        member = -1;
                }
                colMap[i] = member;
            }

            return colMap;
        }

        private static void ReadRowsReflection<T>(string headerLine, StreamReader reader, List<T> result, TableStringPool stringPool) where T : ITable
        {
            string[] columnNames = headerLine.Split('\t');
            var properties = columnNames
                .Select((columnName, index) => (Property: typeof(T).GetProperty(columnName.Split('[').First()), Index: index))
                .Where(column => column.Property != null)
                .GroupBy(column => column.Property!)
                .Select(group => (Property: group.Key, Columns: group.Select(column => column.Index).ToArray()))
                .ToArray();

            while (reader.ReadLine() is { Length: > 0 } dataLine)
            {
                string[] values = dataLine.Split('\t');
                T obj = MapToObject<T>(properties, values, stringPool);
                result.Add(obj);
            }
        }

        static T MapToObject<T>((PropertyInfo Property, int[] Columns)[] properties, string[] values, TableStringPool stringPool) where T : ITable
        {
            T obj = Activator.CreateInstance<T>();

            foreach ((PropertyInfo prop, int[] columns) in properties)
            {
                int i = columns[0];
                if (i < values.Length)
                {
                    if (prop.PropertyType == typeof(List<int>) || prop.PropertyType == typeof(List<double>)
                        || prop.PropertyType == typeof(List<string>))
                    {
                        int last = columns.Length - 1;
                        while (last >= 0 && (columns[last] >= values.Length || string.IsNullOrEmpty(values[columns[last]])))
                            last--;
                        if (last < 0)
                        {
                            object empty = prop.PropertyType == typeof(List<int>)
                                ? EmptyIntList
                                : prop.PropertyType == typeof(List<double>)
                                    ? EmptyDoubleList
                                    : EmptyStringList;
                            prop.SetValue(obj, empty);
                            continue;
                        }
                        IList list = (IList)Activator.CreateInstance(prop.PropertyType)!;
                        for (int column = 0; column <= last; column++)
                        {
                            string value = values[columns[column]];
                            if (list is List<int> integers)
                                integers.Add(string.IsNullOrEmpty(value) ? 0 : int.Parse(value, CultureInfo.InvariantCulture));
                            else if (list is List<double> numbers)
                                numbers.Add(string.IsNullOrEmpty(value) ? 0 : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture));
                            else
                                list.Add(string.IsNullOrEmpty(value) ? string.Empty : stringPool.Intern(value.AsSpan()));
                        }
                        prop.SetValue(obj, list);
                    }
                    else if (prop.PropertyType == typeof(int) || prop.PropertyType == typeof(int?))
                    {
                        if (!string.IsNullOrEmpty(values[i]))
                            prop.SetValue(obj, int.Parse(values[i], CultureInfo.InvariantCulture));
                        else
                            prop.SetValue(obj, null);
                    }
                    else if (prop.PropertyType == typeof(double) || prop.PropertyType == typeof(double?))
                    {
                        if (!string.IsNullOrEmpty(values[i]))
                            prop.SetValue(obj, double.Parse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture));
                        else
                            prop.SetValue(obj, null);
                    }
                    else
                    {
                        string value = values[i];
                        prop.SetValue(obj, string.IsNullOrEmpty(value) ? string.Empty : stringPool.Intern(value.AsSpan()));
                    }
                }
            }

            return obj;
        }
    }
}
