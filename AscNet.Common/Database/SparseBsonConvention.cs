using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Bson.Serialization.Options;
using MongoDB.Bson.Serialization.Serializers;

namespace AscNet.Common.Database
{
    /// <summary>
    /// Prototype-aware sparse BSON serialization convention for AscNet player/character/inventory/stage models.
    /// Lazily inspects a freshly constructed prototype on first serialization (never inside BsonClassMap registration,
    /// avoiding static-constructor re-entrancy) and compiles zero-boxing expression predicates to omit default values,
    /// empty collections/HashSets, and untouched nested mode states while preserving 100% round-trip fidelity.
    /// </summary>
    internal sealed class AscNetSparseBsonConvention : IPostProcessingConvention
    {
        public string Name => "AscNetSparseBson";

        private static readonly HashSet<string> ExcludedTypeNames = new(StringComparer.Ordinal)
        {
            "Account",
            "Guild",
            "VoteRecord",
            "BossInshotRankEntry",
            "TransfiniteTowerRankEntry",
            "SameColorGameRankEntry"
        };

        private static readonly HashSet<string> AlwaysSerializeMembers = new(StringComparer.Ordinal)
        {
            "Id",
            "Uid",
            "Token",
            "PlayerData",
            "DeletionPending",
            "Active",
            "CreationReserved",
            "Version",
            "AuthorizedSeasonId",
            "InitializedSeasonId",
            "Score",
            "PendingDefenseOutcomes",
            "PointRecordInfo",
            "BossActivityNo",
            "BossLevelType",
            "ActivityId"
        };

        private static readonly ConcurrentDictionary<Type, object?> Prototypes = new();
        private static readonly ConcurrentDictionary<Type, Func<object, bool>?> DefaultCheckers = new();
        private static readonly MethodInfo StringEqualsMethod =
            typeof(string).GetMethod(nameof(string.Equals), [typeof(string), typeof(string), typeof(StringComparison)])!;
        private static readonly MethodInfo DoubleToBitsMethod =
            typeof(BitConverter).GetMethod(nameof(BitConverter.DoubleToInt64Bits), [typeof(double)])!;
        private static readonly MethodInfo SingleToBitsMethod =
            typeof(BitConverter).GetMethod(nameof(BitConverter.SingleToInt32Bits), [typeof(float)])!;
        private static readonly MethodInfo IsDefaultNestedMethod =
            typeof(AscNetSparseBsonConvention).GetMethod(nameof(IsNonDefaultNested), BindingFlags.Static | BindingFlags.NonPublic)!;
        private static readonly Func<object, bool> AlwaysTrue = static _ => true;

        public static bool IsEligibleType(Type type)
        {
            if (type.Namespace is null || !type.Namespace.StartsWith("AscNet.Common.", StringComparison.Ordinal))
                return false;
            if (!type.IsClass || type.IsAbstract || type.IsGenericTypeDefinition)
                return false;
            if (ExcludedTypeNames.Contains(type.Name))
                return false;
            if (type.Name.StartsWith("Guild", StringComparison.Ordinal) && !type.Name.StartsWith("PlayerGuild", StringComparison.Ordinal))
                return false;
            return true;
        }

        public void PostProcess(BsonClassMap classMap)
        {
            Type classType = classMap.ClassType;
            if (!IsEligibleType(classType))
                return;

            foreach (BsonMemberMap memberMap in classMap.DeclaredMemberMaps)
            {
                if (memberMap == classMap.IdMemberMap)
                    continue;
                if (memberMap.IsRequired)
                    continue;
                if (memberMap.ShouldSerializeMethod is not null)
                    continue;
                if (AlwaysSerializeMembers.Contains(memberMap.MemberName))
                    continue;
                if (memberMap.MemberInfo.IsDefined(typeof(BsonIdAttribute), inherit: true)
                    || memberMap.MemberInfo.IsDefined(typeof(BsonRequiredAttribute), inherit: true)
                    || memberMap.MemberInfo.IsDefined(typeof(BsonDefaultValueAttribute), inherit: true))
                    continue;

                // Defer prototype creation & expression compilation until first serialization so PostProcess never triggers static ctors.
                LazyMemberPredicate holder = new(classType, memberMap);
                memberMap.SetShouldSerializeMethod(holder.Invoke);
            }
        }

        private sealed class LazyMemberPredicate(Type ownerType, BsonMemberMap memberMap)
        {
            private Func<object, bool>? _compiled;

            public bool Invoke(object obj)
            {
                Func<object, bool>? fn = Volatile.Read(ref _compiled);
                if (fn is null)
                {
                    fn = CompilePredicate() ?? AlwaysTrue;
                    Volatile.Write(ref _compiled, fn);
                }
                return fn(obj);
            }

            private Func<object, bool>? CompilePredicate()
            {
                object? prototype = GetPrototype(ownerType);
                if (prototype is null)
                    return null;

                object? defaultValue;
                try
                {
                    defaultValue = memberMap.Getter(prototype);
                }
                catch
                {
                    return null;
                }

                return BuildShouldSerialize(ownerType, memberMap.MemberInfo, memberMap.Getter, memberMap.MemberType, defaultValue);
            }
        }

        private static object? GetPrototype(Type type) =>
            Prototypes.GetOrAdd(type, static t => TryCreatePrototype(t));

        private static bool IsNonDefaultNested(object? current, Type memberType)
        {
            if (current is null || current.GetType() != memberType)
                return true;
            Func<object, bool>? isDefault = GetOrBuildIsDefaultChecker(memberType);
            return isDefault is null || !isDefault(current);
        }

        private static PropertyInfo? TryGetCollectionCountProperty(Type type)
        {
            if (typeof(ICollection).IsAssignableFrom(type))
                return type.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public)
                    ?? typeof(ICollection).GetProperty(nameof(ICollection.Count));

            if (type.IsGenericType)
            {
                PropertyInfo? countProp = type.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                if (countProp is not null && countProp.PropertyType == typeof(int))
                {
                    foreach (Type iface in type.GetInterfaces())
                    {
                        if (iface.IsGenericType && (iface.GetGenericTypeDefinition() == typeof(ICollection<>)
                            || iface.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>)))
                        {
                            return countProp;
                        }
                    }
                }
            }

            return null;
        }

        private static Expression? TryBuildMemberAccess(ParameterExpression objParam, Type ownerType, MemberInfo memberInfo)
        {
            Expression typedOwner = Expression.Convert(objParam, ownerType);
            if (memberInfo is PropertyInfo prop && prop.GetMethod is { IsPublic: true })
                return Expression.Property(typedOwner, prop);
            if (memberInfo is FieldInfo field && field.IsPublic)
                return Expression.Field(typedOwner, field);
            return null;
        }

        private static Func<object, bool>? BuildShouldSerialize(
            Type ownerType,
            MemberInfo memberInfo,
            Func<object, object> fallbackGetter,
            Type memberType,
            object? defaultValue)
        {
            ParameterExpression objParam = Expression.Parameter(typeof(object), "o");
            Expression? memberExpr = TryBuildMemberAccess(objParam, ownerType, memberInfo);

            if (memberExpr is not null)
            {
                Expression? body = BuildConditionExpression(memberExpr, memberType, defaultValue);
                if (body is not null)
                    return Expression.Lambda<Func<object, bool>>(body, objParam).Compile();
                return null;
            }

            return BuildFallbackShouldSerialize(fallbackGetter, memberType, defaultValue);
        }

        private static Expression? BuildConditionExpression(Expression memberExpr, Type memberType, object? defaultValue)
        {
            PropertyInfo? countProp = TryGetCollectionCountProperty(memberType);
            if (defaultValue is null)
            {
                if (!memberType.IsValueType)
                    return Expression.NotEqual(memberExpr, Expression.Constant(null, memberType));

                if (Nullable.GetUnderlyingType(memberType) is not null)
                    return Expression.Property(memberExpr, "HasValue");

                return null;
            }

            if (memberType == typeof(int) || memberType == typeof(uint)
                || memberType == typeof(long) || memberType == typeof(ulong)
                || memberType == typeof(short) || memberType == typeof(ushort)
                || memberType == typeof(byte) || memberType == typeof(sbyte)
                || memberType == typeof(bool) || memberType.IsEnum)
            {
                return Expression.NotEqual(memberExpr, Expression.Constant(defaultValue, memberType));
            }

            if (memberType == typeof(double))
            {
                long defBits = BitConverter.DoubleToInt64Bits((double)defaultValue);
                return Expression.NotEqual(
                    Expression.Call(DoubleToBitsMethod, memberExpr),
                    Expression.Constant(defBits));
            }

            if (memberType == typeof(float))
            {
                int defBits = BitConverter.SingleToInt32Bits((float)defaultValue);
                return Expression.NotEqual(
                    Expression.Call(SingleToBitsMethod, memberExpr),
                    Expression.Constant(defBits));
            }

            if (memberType == typeof(string))
            {
                return Expression.Not(Expression.Call(
                    StringEqualsMethod,
                    memberExpr,
                    Expression.Constant((string)defaultValue, typeof(string)),
                    Expression.Constant(StringComparison.Ordinal)));
            }

            if (countProp is not null)
            {
                int defCount = (int)countProp.GetValue(defaultValue)!;
                if (defCount == 0)
                {
                    ParameterExpression local = Expression.Variable(memberType, "c");
                    Expression countAccess = countProp.DeclaringType == typeof(ICollection)
                        ? Expression.Property(Expression.Convert(local, typeof(ICollection)), countProp)
                        : Expression.Property(local, countProp);
                    return Expression.Block(
                        [local],
                        Expression.Assign(local, memberExpr),
                        Expression.OrElse(
                            Expression.Equal(local, Expression.Constant(null, memberType)),
                            Expression.GreaterThan(countAccess, Expression.Constant(0))));
                }
                return null;
            }

            if (IsEligibleType(memberType))
            {
                // If the parent initializes this nested property to a non-default state (e.g. EquipChipAutoRecycleSite
                // with RecycleStar = [1, 2, 3, 4]), never omit it based on memberType's own blank prototype.
                Func<object, bool>? defaultChecker = GetOrBuildIsDefaultChecker(memberType);
                if (defaultChecker is null || !defaultChecker(defaultValue))
                    return null;

                return Expression.Call(
                    IsDefaultNestedMethod,
                    Expression.Convert(memberExpr, typeof(object)),
                    Expression.Constant(memberType, typeof(Type)));
            }

            return null;
        }

        private static Func<object, bool>? BuildFallbackShouldSerialize(Func<object, object> getter, Type memberType, object? defaultValue)
        {
            PropertyInfo? countProp = TryGetCollectionCountProperty(memberType);
            if (defaultValue is null)
                return obj => getter(obj) is not null;
            if (memberType == typeof(string))
            {
                string def = (string)defaultValue;
                return obj => !string.Equals((string?)getter(obj), def, StringComparison.Ordinal);
            }
            if (memberType.IsValueType)
            {
                object def = defaultValue;
                return obj => !Equals(getter(obj), def);
            }
            if (countProp is not null)
            {
                if ((int)countProp.GetValue(defaultValue)! == 0)
                    return obj => getter(obj) is not { } val || (int)countProp.GetValue(val)! > 0;
                return null;
            }
            if (IsEligibleType(memberType))
            {
                Func<object, bool>? defaultChecker = GetOrBuildIsDefaultChecker(memberType);
                if (defaultChecker is null || !defaultChecker(defaultValue))
                    return null;
                return obj => IsNonDefaultNested(getter(obj), memberType);
            }
            return null;
        }

        private static Func<object, bool>? GetOrBuildIsDefaultChecker(Type type)
        {
            if (DefaultCheckers.TryGetValue(type, out Func<object, bool>? cached))
                return cached;

            Func<object, bool>? built = BuildIsDefaultChecker(type, new HashSet<Type>());
            return DefaultCheckers.GetOrAdd(type, built);
        }

        private static Func<object, bool>? BuildIsDefaultChecker(Type type, HashSet<Type> visiting)
        {
            if (!IsEligibleType(type) || !visiting.Add(type))
                return null;

            try
            {
                object? prototype = GetPrototype(type);
                if (prototype is null)
                    return null;

                BsonClassMap classMap;
                try
                {
                    classMap = BsonClassMap.LookupClassMap(type);
                }
                catch
                {
                    return null;
                }

                ParameterExpression objParam = Expression.Parameter(typeof(object), "o");
                ParameterExpression typedVar = Expression.Variable(type, "t");
                Expression? anyNonDefault = null;
                List<Func<object, bool>>? fallbackChecks = null;

                for (BsonClassMap? current = classMap; current is not null && current.ClassType != typeof(object); current = current.BaseClassMap)
                {
                    foreach (BsonMemberMap memberMap in current.DeclaredMemberMaps)
                    {
                        if (memberMap.IsRequired || memberMap == current.IdMemberMap)
                            return null;

                        object? def;
                        try
                        {
                            def = memberMap.Getter(prototype);
                        }
                        catch
                        {
                            return null;
                        }

                        Expression? memberExpr = memberMap.MemberInfo is PropertyInfo p && p.GetMethod is { IsPublic: true }
                            ? Expression.Property(typedVar, p)
                            : memberMap.MemberInfo is FieldInfo f && f.IsPublic
                                ? Expression.Field(typedVar, f)
                                : null;

                        if (memberExpr is not null)
                        {
                            Expression? cond = BuildConditionExpression(memberExpr, memberMap.MemberType, def);
                            if (cond is null)
                                return null;
                            anyNonDefault = anyNonDefault is null ? cond : Expression.OrElse(anyNonDefault, cond);
                        }
                        else
                        {
                            Func<object, bool>? check = BuildFallbackShouldSerialize(memberMap.Getter, memberMap.MemberType, def);
                            if (check is null)
                                return null;
                            (fallbackChecks ??= []).Add(check);
                        }
                    }
                }

                Func<object, bool>? compiledFast = null;
                if (anyNonDefault is not null)
                {
                    Expression body = Expression.Block(
                        [typedVar],
                        Expression.Assign(typedVar, Expression.Convert(objParam, type)),
                        Expression.Not(anyNonDefault));
                    compiledFast = Expression.Lambda<Func<object, bool>>(body, objParam).Compile();
                }

                if (fallbackChecks is null)
                    return compiledFast ?? AlwaysTrue;

                Func<object, bool>[] extra = fallbackChecks.ToArray();
                return instance =>
                {
                    if (compiledFast is not null && !compiledFast(instance))
                        return false;
                    for (int i = 0; i < extra.Length; i++)
                    {
                        if (extra[i](instance))
                            return false;
                    }
                    return true;
                };
            }
            finally
            {
                visiting.Remove(type);
            }
        }

        private static object? TryCreatePrototype(Type type)
        {
            try
            {
                return Activator.CreateInstance(type, nonPublic: true);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Writes <see cref="Dictionary{TKey, TValue}"/> (<c>int -> int</c>) as BSON <see cref="DictionaryRepresentation.ArrayOfDocuments"/>
    /// while also reading legacy <see cref="BsonType.Document"/> payloads (such as pre-sparse empty <c>{}</c>) without throwing.
    /// </summary>
    public sealed class LegacyCompatibleIntDictionarySerializer : SerializerBase<Dictionary<int, int>>
    {
        private static readonly DictionaryInterfaceImplementerSerializer<Dictionary<int, int>> ArraySerializer =
            new(DictionaryRepresentation.ArrayOfDocuments);

        public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, Dictionary<int, int> value)
        {
            ArraySerializer.Serialize(context, args, value);
        }

        public override Dictionary<int, int> Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
        {
            IBsonReader reader = context.Reader;
            BsonType bsonType = reader.GetCurrentBsonType();
            switch (bsonType)
            {
                case BsonType.Null:
                    reader.ReadNull();
                    return new Dictionary<int, int>();
                case BsonType.Array:
                    return ArraySerializer.Deserialize(context, args) ?? new Dictionary<int, int>();
                case BsonType.Document:
                    Dictionary<int, int> result = new();
                    reader.ReadStartDocument();
                    while (reader.ReadBsonType() != BsonType.EndOfDocument)
                    {
                        string name = reader.ReadName();
                        int val = reader.GetCurrentBsonType() switch
                        {
                            BsonType.Int32 => reader.ReadInt32(),
                            BsonType.Int64 => checked((int)reader.ReadInt64()),
                            _ => throw new FormatException($"Cannot deserialize int value from BsonType '{reader.GetCurrentBsonType()}'.")
                        };
                        if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int key))
                            result[key] = val;
                    }
                    reader.ReadEndDocument();
                    return result;
                default:
                    throw new FormatException($"Cannot deserialize a 'Dictionary<Int32, Int32>' from BsonType '{bsonType}'.");
            }
        }
    }
}
