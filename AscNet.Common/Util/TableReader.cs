using AscNet.Logging;
using System.Collections.Concurrent;
using System.Collections;
using System.Globalization;
using System.Reflection;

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

    public static class TableReaderV2
    {
        private static readonly ConcurrentDictionary<Type, object> cache = new();
        private static readonly ConcurrentDictionary<(Type TableType, string IndexName, Type KeyType), object> indexCache = new();
        private static readonly ConcurrentDictionary<(Type TableType, string IndexName, Type KeyType), object> lookupCache = new();
        private static readonly ConcurrentDictionary<Type, object> coldLoadGates = new();
        private static readonly ReaderWriterLockSlim cacheResetLock = new();
        private static readonly Logger c = new(typeof(TableReaderV2), nameof(TableReaderV2), LogLevel.DEBUG, LogLevel.DEBUG);

        public static List<T> Parse<T>() where T : ITable
        {
            if (cache.TryGetValue(typeof(T), out object? cached))
                return (List<T>)cached;

            cacheResetLock.EnterReadLock();
            try
            {
                if (cache.TryGetValue(typeof(T), out cached))
                    return (List<T>)cached;

                object gate = coldLoadGates.GetOrAdd(typeof(T), static _ => new object());
                lock (gate)
                {
                    if (cache.TryGetValue(typeof(T), out cached))
                        return (List<T>)cached;

                    List<T> result = new();
                    string? path = null;

                    try
                    {
                        path = JsonSnapshot.ResolvePath(T.File);
                        ReadRows(path, result);
                        c.Debug($"{typeof(T).Name} Loaded From {path}");

                        cache.TryAdd(typeof(T), result);
                    }
                    catch (Exception ex)
                    {
                        c.Error($"Failed to load {typeof(T).Name} from '{path ?? T.File}': {ex.GetType().Name}: {ex.Message}");
                    }

                    return result;
                }
            }
            finally
            {
                cacheResetLock.ExitReadLock();
            }
        }

        public static IReadOnlyDictionary<TKey, T> GetOrBuildIndex<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (indexCache.TryGetValue(cacheKey, out object? cached))
                return (IReadOnlyDictionary<TKey, T>)cached;

            List<T> rows = Parse<T>();
            Dictionary<TKey, T> index = new(rows.Count);
            foreach (T row in rows)
                index.TryAdd(keySelector(row), row);

            return cache.ContainsKey(typeof(T))
                ? (IReadOnlyDictionary<TKey, T>)indexCache.GetOrAdd(cacheKey, index)
                : index;
        }

        public static IReadOnlyDictionary<TKey, IReadOnlyList<T>> GetOrBuildLookup<T, TKey>(
            string indexName,
            Func<T, TKey> keySelector)
            where T : ITable
            where TKey : notnull
        {
            var cacheKey = (typeof(T), indexName, typeof(TKey));
            if (lookupCache.TryGetValue(cacheKey, out object? cached))
                return (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)cached;

            List<T> rows = Parse<T>();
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

            return cache.ContainsKey(typeof(T))
                ? (IReadOnlyDictionary<TKey, IReadOnlyList<T>>)lookupCache.GetOrAdd(cacheKey, lookup)
                : lookup;
        }

        public static void ClearCache()
        {
            cacheResetLock.EnterWriteLock();
            try
            {
                cache.Clear();
                regionCache.Clear();
                indexCache.Clear();
                lookupCache.Clear();
            }
            finally
            {
                cacheResetLock.ExitWriteLock();
            }
        }

        private static readonly ConcurrentDictionary<(Type, string), object> regionCache = new();

        /// <summary>
        /// The table as the given region's client has it: Resources/regions/&lt;region&gt;/&lt;T.File&gt; when that overlay exists
        /// (see Docs/development.md "Region tables"), else the shared table. EN and unknown regions always read the shared table.
        /// </summary>
        public static List<T> Parse<T>(string? region) where T : ITable
        {
            if (string.IsNullOrEmpty(region))
                return Parse<T>();
            if (regionCache.TryGetValue((typeof(T), region), out object? cached))
                return (List<T>)cached;
            string overlay = JsonSnapshot.ResolvePath(Path.Combine("regions", region, T.File));
            if (!File.Exists(overlay))
                return Parse<T>();
            cacheResetLock.EnterReadLock();
            try
            {
                return (List<T>)regionCache.GetOrAdd((typeof(T), region), _ =>
                {
                    List<T> rows = new();
                    ReadRows(overlay, rows);
                    c.Debug($"{typeof(T).Name} Loaded From {overlay}");
                    return rows;
                });
            }
            finally
            {
                cacheResetLock.ExitReadLock();
            }
        }

        private static void ReadRows<T>(string path, List<T> result) where T : ITable
        {
            using var reader = new StreamReader(path);
            // Read the header line to get column names
            string headerLine = reader.ReadLine()!;
            string[] columnNames = headerLine.Split('\t');
            var properties = columnNames
                .Select((columnName, index) => (Property: typeof(T).GetProperty(columnName.Split('[').First()), Index: index))
                .Where(column => column.Property != null)
                .GroupBy(column => column.Property!)
                .Select(group => (Property: group.Key, Columns: group.Select(column => column.Index).ToArray()))
                .ToArray();

            // Read data lines and parse them into objects
            while (!reader.EndOfStream)
            {
                string dataLine = reader.ReadLine()!;
                if (string.IsNullOrEmpty(dataLine))
                    break;

                string[] values = dataLine.Split('\t');

                T obj = MapToObject<T>(properties, values);
                result.Add(obj);
            }
        }

        static T MapToObject<T>((PropertyInfo Property, int[] Columns)[] properties, string[] values) where T : ITable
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
                        IList list = (IList)Activator.CreateInstance(prop.PropertyType)!;
                        for (int column = 0; column <= last; column++)
                        {
                            string value = values[columns[column]];
                            if (list is List<int> integers)
                                integers.Add(string.IsNullOrEmpty(value) ? 0 : int.Parse(value, CultureInfo.InvariantCulture));
                            else if (list is List<double> numbers)
                                numbers.Add(string.IsNullOrEmpty(value) ? 0 : double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture));
                            else
                                list.Add(value);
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
                        prop.SetValue(obj, values[i]);
                    }
                }
            }

            return obj;
        }
    }
}

