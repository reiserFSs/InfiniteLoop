using System.Diagnostics;
using System.Globalization;
using AscNet.Common.Util;

namespace AscNet.SDKServer.Models
{
    public abstract record RemoteConfigValue
    {
        private RemoteConfigValue() { }

        public sealed record Int(int Value) : RemoteConfigValue;
        public sealed record Float(float Value) : RemoteConfigValue;
        public sealed record Bool(bool Value) : RemoteConfigValue;
        public sealed record Text(string Value) : RemoteConfigValue;

        public string WireType => this switch
        {
            Int => "int",
            Float => "float",
            Bool => "bool",
            Text => "string",
            _ => throw new UnreachableException()
        };

        public string WireValue => this switch
        {
            Int(int v) => v.ToString(CultureInfo.InvariantCulture),
            Float(float v) => v.ToString(CultureInfo.InvariantCulture),
            Bool(bool v) => v ? "1" : "0",
            Text(string v) => v,
            _ => throw new UnreachableException()
        };
    }

    public class RemoteConfig
    {
        [PropertyOrder(0)]
        public string Key { get; set; } = string.Empty;

        [PropertyOrder(1)]
        public string Type { get; set; } = string.Empty;

        [PropertyOrder(2)]
        public string Value { get; set; } = string.Empty;

        public static RemoteConfig Create(string key, RemoteConfigValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return new RemoteConfig
            {
                Key = key,
                Type = value.WireType,
                Value = value.WireValue
            };
        }
    }

    public static class RemoteConfigExtension
    {
        public static void AddConfig(this List<RemoteConfig> remoteConfigs, string key, RemoteConfigValue value) =>
            remoteConfigs.Add(RemoteConfig.Create(key, value));

        public static void AddConfig(this List<RemoteConfig> remoteConfigs, string key, int value) =>
            remoteConfigs.AddConfig(key, new RemoteConfigValue.Int(value));

        public static void AddConfig(this List<RemoteConfig> remoteConfigs, string key, float value) =>
            remoteConfigs.AddConfig(key, new RemoteConfigValue.Float(value));

        public static void AddConfig(this List<RemoteConfig> remoteConfigs, string key, bool value) =>
            remoteConfigs.AddConfig(key, new RemoteConfigValue.Bool(value));

        public static void AddConfig(this List<RemoteConfig> remoteConfigs, string key, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            remoteConfigs.AddConfig(key, new RemoteConfigValue.Text(value));
        }

        /// <summary>Replaces every row named <paramref name="key"/> with one row of this value.</summary>
        public static void SetConfig(this List<RemoteConfig> remoteConfigs, string key, RemoteConfigValue value)
        {
            ArgumentNullException.ThrowIfNull(value);
            remoteConfigs.RemoveAll(row => row.Key == key);
            remoteConfigs.AddConfig(key, value);
        }

        public static void SetConfig(this List<RemoteConfig> remoteConfigs, string key, int value) =>
            remoteConfigs.SetConfig(key, new RemoteConfigValue.Int(value));

        public static void SetConfig(this List<RemoteConfig> remoteConfigs, string key, float value) =>
            remoteConfigs.SetConfig(key, new RemoteConfigValue.Float(value));

        public static void SetConfig(this List<RemoteConfig> remoteConfigs, string key, bool value) =>
            remoteConfigs.SetConfig(key, new RemoteConfigValue.Bool(value));

        public static void SetConfig(this List<RemoteConfig> remoteConfigs, string key, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            remoteConfigs.SetConfig(key, new RemoteConfigValue.Text(value));
        }
    }
}
