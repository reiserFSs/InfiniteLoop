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
        JObject jp = JObject.Parse(File.ReadAllText(ResourcePath("regions", "jp", "Configs", "shop_names.json")));
        foreach (JProperty shop in shops.Properties())
            AssertEqual(true, jp["shops"]![shop.Name] is not null, $"jp name for shop {shop.Name}");
        foreach (JObject row in ((JArray)baseInfos["ShopBaseInfoList"]!).OfType<JObject>())
            AssertEqual(true, jp["baseInfos"]![row["Id"]!.ToString()] is not null, $"jp base-info name for {row["Id"]}");

        AssertEqual("記憶ショップ", ShopModule.ShopNames.Shop("jp", 406u, "6★Memory Shop").Substring(2),
            "jp 6-star memory shop name");
        AssertEqual("Memory Shop", ShopModule.ShopNames.Shop(null, 406u, "Memory Shop"), "null region keeps EN");
        AssertEqual("Memory Shop", ShopModule.ShopNames.Shop("en", 406u, "Memory Shop"), "en keeps EN");
        AssertEqual("Memory Shop", ShopModule.ShopNames.Shop("tw", 406u, "Memory Shop"), "region without overlay keeps EN");
        AssertEqual("Unlisted", ShopModule.ShopNames.Shop("jp", 4_000_000_000u, "Unlisted"), "unlisted id keeps EN");
        AssertEqual("Unlisted", ShopModule.ShopNames.BaseInfo("../jp", 1u, "Unlisted"), "unknown region string is not a path");
    }
}
