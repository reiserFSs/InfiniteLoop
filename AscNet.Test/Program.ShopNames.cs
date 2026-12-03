using AscNet.GameServer.Handlers;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal static partial class Program
{
    /// <summary>
    /// The shared shop snapshots carry EN names only. A JP client must get the Resources/regions/jp/Configs/shop_names.json
    /// names for every shop and base-info row, while EN, an unlisted region and an unlisted id keep the EN name.
    /// </summary>
    private static void ValidateShopNames()
    {
        JObject shops = JObject.Parse(File.ReadAllText(ResourcePath("Configs", "client_shops.json")));
        JObject baseInfos = JObject.Parse(File.ReadAllText(ResourcePath("Configs", "shop_base_infos.json")));
        foreach (string region in new[] { "jp", "tw", "kr", "cn" })
        {
            JObject names = JObject.Parse(File.ReadAllText(ResourcePath("regions", region, "Configs", "shop_names.json")));
            foreach (JProperty shop in shops.Properties())
                AssertEqual(true, names["shops"]![shop.Name] is not null, $"{region} name for shop {shop.Name}");
            foreach (JObject row in ((JArray)baseInfos["ShopBaseInfoList"]!).OfType<JObject>())
                AssertEqual(true, names["baseInfos"]![row["Id"]!.ToString()] is not null, $"{region} base-info name for {row["Id"]}");
        }

        AssertEqual("記憶ストア", ShopModule.ShopNames.Shop("jp", 406u, "6★Memory Shop").Substring(2),
            "jp 6-star memory shop name");
        AssertEqual("Memory Shop", ShopModule.ShopNames.Shop(null, 406u, "Memory Shop"), "null region keeps EN");
        AssertEqual("Memory Shop", ShopModule.ShopNames.Shop("en", 406u, "Memory Shop"), "en keeps EN");
        AssertEqual(false, ShopModule.ShopNames.Shop("tw", 406u, "Memory Shop") == "Memory Shop", "tw overlay applies");
        AssertEqual(false, ShopModule.ShopNames.Shop("kr", 406u, "Memory Shop") == "Memory Shop", "kr overlay applies");
        AssertEqual(false, ShopModule.ShopNames.Shop("cn", 406u, "Memory Shop") == "Memory Shop", "cn overlay applies");
        AssertEqual("Unlisted", ShopModule.ShopNames.Shop("jp", 4_000_000_000u, "Unlisted"), "unlisted id keeps EN");
        AssertEqual("Unlisted", ShopModule.ShopNames.BaseInfo("../jp", 1u, "Unlisted"), "unknown region string is not a path");
    }
}
