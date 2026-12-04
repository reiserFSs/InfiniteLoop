using AscNet.Logging;
using System.Collections.Concurrent;
using System.Collections;
using System.Globalization;
using System.Reflection;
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

    public sealed class TableStringPool
    {
        private string?[]? _buckets;
        private int _count;

        public string Intern(ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
                return string.Empty;

            string?[] buckets = _buckets ??= new string?[256];
            int mask = buckets.Length - 1;
            int idx = string.GetHashCode(value) & mask;

            while (true)
            {
                string? existing = buckets[idx];
                if (existing is null)
                {
                    string created = value.ToString();
                    buckets[idx] = created;
                    if (++_count * 3 >= buckets.Length * 2)
                        Resize();
                    return created;
                }

                if (existing.AsSpan().SequenceEqual(value))
                    return existing;

                idx = (idx + 1) & mask;
            }
        }

        private void Resize()
        {
            string?[] oldBuckets = _buckets!;
            string?[] newBuckets = new string?[oldBuckets.Length * 2];
            int mask = newBuckets.Length - 1;

            for (int i = 0; i < oldBuckets.Length; i++)
            {
                string? entry = oldBuckets[i];
                if (entry is null)
                    continue;

                int idx = string.GetHashCode(entry.AsSpan()) & mask;
                while (newBuckets[idx] is not null)
                    idx = (idx + 1) & mask;
                newBuckets[idx] = entry;
            }

            _buckets = newBuckets;
        }
    }

    public static class TableReaderV2
    {
        public static readonly List<int> EmptyIntList = new(0);
        public static readonly List<double> EmptyDoubleList = new(0);
        public static readonly List<string> EmptyStringList = new(0);

        private delegate int ResolveMemberDelegate(string name, out bool isList);
        private delegate T ParseRowDelegate<out T>(ReadOnlySpan<char> line, ReadOnlySpan<int> colMap, TableStringPool stringPool);

        private abstract record RowParser<T> where T : ITable
        {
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

        private static RowParser<T> CreateGeneratedParser<T>()
            where T : ITableRowParser<T>
        {
            return new RowParser<T>.Generated(T.ResolveMember, T.ParseRow);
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
        }

        private static CacheGeneration currentGeneration = new();
        private static readonly Logger c = new(typeof(TableReaderV2), nameof(TableReaderV2), LogLevel.DEBUG, LogLevel.DEBUG);

        public static List<T> Parse<T>() where T : ITable
        {
            return Parse<T>(Volatile.Read(ref currentGeneration));
        }

        private static List<T> Parse<T>(CacheGeneration generation) where T : ITable
        {
            if (generation.Tables.TryGetValue(typeof(T), out object? cached))
                return (List<T>)cached;

            object gate = generation.ColdLoadGates.GetOrAdd(typeof(T), static _ => new object());
            lock (gate)
            {
                if (generation.Tables.TryGetValue(typeof(T), out cached))
                    return (List<T>)cached;

                List<T> result = new();
                string? path = null;

                try
                {
                    path = JsonSnapshot.ResolvePath(T.File);
                    ReadRows(path, result);
                    c.Debug($"{typeof(T).Name} Loaded From {path}");

                    generation.Tables.TryAdd(typeof(T), result);
                }
                catch (Exception ex)
                {
                    c.Error($"Failed to load {typeof(T).Name} from '{path ?? T.File}': {ex.GetType().Name}: {ex.Message}");
                }

                return result;
            }
        }

        public static IReadOnlyDictionary<TKey, T> GetOrBuildIndex<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (generation.Indexes.TryGetValue(cacheKey, out object? cached))
                return (IReadOnlyDictionary<TKey, T>)cached;

            List<T> rows = Parse<T>(generation);
            Dictionary<TKey, T> index = new(rows.Count);
            foreach (T row in rows)
                index.TryAdd(keySelector(row), row);

            return generation.Tables.ContainsKey(typeof(T))
                ? (IReadOnlyDictionary<TKey, T>)generation.Indexes.GetOrAdd(cacheKey, index)
                : index;
        }

        public static IReadOnlyDictionary<TKey, IReadOnlyList<T>> GetOrBuildLookup<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            CacheGeneration generation = Volatile.Read(ref currentGeneration);
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (generation.Lookups.TryGetValue(cacheKey, out object? cached))
                return (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)cached;

            List<T> rows = Parse<T>(generation);
            Dictionary<TKey, List<T>> grouped = new();
            foreach (T row in rows)
            {
                TKey key = keySelector(row);
                if (!grouped.TryGetValue(key, out List<T>? list))
                {
                    list = new List<T>();
                    grouped[key] = list;
                }
                list.Add(row);
            }

            Dictionary<TKey, IReadOnlyList<T>> lookup = new(grouped.Count);
            foreach (KeyValuePair<TKey, List<T>> pair in grouped)
                lookup[pair.Key] = pair.Value;

            return generation.Tables.ContainsKey(typeof(T))
                ? (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)generation.Lookups.GetOrAdd(cacheKey, lookup)
                : lookup;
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

            string overlay = JsonSnapshot.ResolvePath(Path.Combine("regions", region, T.File));
            if (!File.Exists(overlay))
                return Parse<T>(generation);

            object gate = generation.RegionColdLoadGates.GetOrAdd(cacheKey, static _ => new object());
            lock (gate)
            {
                if (generation.RegionTables.TryGetValue(cacheKey, out cached))
                    return (List<T>)cached;

                List<T> rows = new();
                ReadRows(overlay, rows);
                c.Debug($"{typeof(T).Name} Loaded From {overlay}");
                generation.RegionTables.TryAdd(cacheKey, rows);
                return rows;
            }
        }

        private static void ReadRows<T>(string path, List<T> result) where T : ITable
        {
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
            string? headerLine = reader.ReadLine();
            if (headerLine is null)
                throw new InvalidDataException("Table header line is missing.");

            TableStringPool stringPool = new();

            switch (ParserCache<T>.Parser)
            {
                case RowParser<T>.Generated generated:
                    int[] colMap = BuildColumnMap(headerLine, generated.ResolveMember);
                    while (reader.ReadLine() is { Length: > 0 } dataLine)
                        result.Add(generated.ParseRow(dataLine.AsSpan(), colMap, stringPool));
                    break;

                case RowParser<T>.Reflection:
                    ReadRowsReflection(headerLine, reader, result, stringPool);
                    break;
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

