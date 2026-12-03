using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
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

        // Purchase packages: every listed id has Name/Desc text in each non-EN region; EN and unknown ids are untouched.
        JArray purchases = (JArray)JObject.Parse(File.ReadAllText(ResourcePath("Configs", "client_purchases.json")))["Purchases"]!;
        foreach (string region in new[] { "jp", "tw", "kr", "cn" })
        {
            JObject names = JObject.Parse(File.ReadAllText(ResourcePath("regions", region, "Configs", "purchase_names.json")));
            // Region-only packages (the CN monthly passes) already carry that region's own text.
            foreach (JObject purchase in purchases.OfType<JObject>().Where(row => row["Regions"] is not JArray regions
                         || (regions.Any(name => (string?)name == region) && regions.Count > 1)))
            {
                string id = purchase["Id"]!.ToString();
                foreach (string field in new[] { "Name", "Desc" })
                    if (purchase[field]?.Type == JTokenType.String)
                        AssertEqual(true, names[id]?[field] is not null, $"{region} purchase {id} {field}");
            }
        }
        Dictionary<dynamic, dynamic> info = new() { ["Id"] = 90842u, ["Name"] = "Lv.20 Meritorious Pack", ["Desc"] = "Lv.20 Meritorious Pack" };
        PurchaseCatalog.Localize(info, "jp");
        AssertEqual(false, (string)info["Name"] == "Lv.20 Meritorious Pack", "jp purchase name applies");
        info = new() { ["Id"] = 90842u, ["Name"] = "Lv.20 Meritorious Pack" };
        PurchaseCatalog.Localize(info, null);
        AssertEqual("Lv.20 Meritorious Pack", (string)info["Name"], "EN purchase name is untouched");
        AssertEqual("Serum Daily Supply", PurchaseCatalog.LocalName(90943u, null, "Serum Daily Supply"), "EN daily-notify name is untouched");
        AssertEqual(false, PurchaseCatalog.LocalName(90943u, "kr", "Serum Daily Supply") == "Serum Daily Supply", "kr daily-notify name applies");

        // Fixed server texts: EN is exactly the original wording, every gate region differs from it.
        AssertEqual("System - Lucia", ServerText.Lucia(null), "EN Lucia name");
        AssertEqual("Hello A! F\n\nTry '/help' to get started", ServerText.LoginGreeting("en", "A", "F"), "EN greeting");
        AssertEqual("Cycle 3 complete. Stages cleared: 4. Ore earned: 5.", ServerText.StrongholdCycleResult(null, 3, 4, 5), "EN cycle result");
        foreach (string region in new[] { "jp", "tw", "kr", "cn" })
        {
            AssertEqual(false, ServerText.Lucia(region) == ServerText.Lucia(null), $"{region} Lucia name");
            AssertEqual(false, ServerText.LoginGreeting(region, "A", "F") == ServerText.LoginGreeting(null, "A", "F"), $"{region} greeting");
            AssertEqual(true, ServerText.LoginGreeting(region, "A", "F").Contains("/help") && ServerText.LoginGreeting(region, "A", "F").Contains('A'), $"{region} greeting keeps name and /help");
            AssertEqual(false, ServerText.StrongholdSender(region) == ServerText.StrongholdSender(null), $"{region} stronghold sender");
            AssertEqual(false, ServerText.StrongholdResultTitle(region) == ServerText.StrongholdUnclaimedTitle(region), $"{region} stronghold titles differ");
            AssertEqual(true, ServerText.StrongholdCycleResult(region, 3, 4, 5).Contains('3') && ServerText.StrongholdCycleResult(region, 3, 4, 5).Contains('5'), $"{region} cycle result numbers");
            AssertEqual(true, ServerText.StrongholdUnclaimedReward(region, "D").Contains('D'), $"{region} unclaimed reward keeps desc");
        }

        info = new() { ["Id"] = 1u, ["Name"] = "Unlisted" };
        PurchaseCatalog.Localize(info, "jp");
        AssertEqual("Unlisted", (string)info["Name"], "unlisted purchase id is untouched");
    }

    /// <summary>
    /// The same requests answered for an EN, JP and TW player: names follow the player's client region, EN keeps the snapshot text.
    /// </summary>
    private static void ValidateRegionTextRequests()
    {
        const long playerId = 99_850;
        JObject shops = JObject.Parse(File.ReadAllText(ResourcePath("Configs", "client_shops.json")));
        JObject baseInfos = JObject.Parse(File.ReadAllText(ResourcePath("Configs", "shop_base_infos.json")));
        JArray purchases = (JArray)JObject.Parse(File.ReadAllText(ResourcePath("Configs", "client_purchases.json")))["Purchases"]!;
        JObject purchase = purchases.OfType<JObject>().Single(row => (uint)row["Id"]! == 90842u);
        string enShopName = (string)shops["406"]!["Name"]!;
        JObject baseInfo = ((JArray)baseInfos["ShopBaseInfoList"]!).OfType<JObject>().Single(row => (uint)row["Id"]! == 406u);
        string enBaseName = (string)baseInfo["Name"]!;

        using MongoCollectionOverride noOpStages = MongoCollectionOverride.InstallNoOpStageCollection();
        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
        Player player = CreateDrawCompatibilityPlayer(playerId);
        using LoopbackSessionHarness harness = new(CreateDrawCompatibilityCharacter(playerId), player,
            CreateDrawCompatibilityInventory(playerId, []), "region-text-requests");
        int id = 49_650_000;
        T Call<T>(string name, object request) where T : class
        {
            InvokeRegisteredRequestHandler(name + "Request", harness.Session, ++id, request);
            return ReadResponsePayload<T>(harness, id, name + "Response", name, maxPacketsToRead: 16);
        }
        string Field(IEnumerable<dynamic> rows, uint rowId, string field) =>
            (string)Convert.ToString(rows.Single(row => Convert.ToUInt32(((dynamic)row)["Id"]) == rowId)[field])!;

        foreach (string? region in new string?[] { null, "jp", "tw" })
        {
            player.ClientRegion = region;
            string expectedShop = region is null ? enShopName : (string)JObject.Parse(File.ReadAllText(
                ResourcePath("regions", region, "Configs", "shop_names.json")))["shops"]!["406"]!;
            string expectedBase = region is null ? enBaseName : (string)JObject.Parse(File.ReadAllText(
                ResourcePath("regions", region, "Configs", "shop_names.json")))["baseInfos"]!["406"]!;
            string expectedPack = region is null ? (string)purchase["Name"]! : (string)JObject.Parse(File.ReadAllText(
                ResourcePath("regions", region, "Configs", "purchase_names.json")))["90842"]!["Name"]!;
            AssertEqual(region is null, expectedShop == enShopName && expectedBase == enBaseName, $"{region ?? "en"} expected names differ from EN only for a region");

            AssertEqual(expectedBase, Field(Call<GetShopBaseInfoResponse>("GetShopBaseInfo", new GetShopBaseInfoRequest()).ShopBaseInfoList, 406u, "Name"),
                $"{region ?? "en"} GetShopBaseInfo name");
            GetFixedShopAllInfoResponse all = Call<GetFixedShopAllInfoResponse>("GetFixedShopAllInfo",
                new GetFixedShopAllInfoRequest { IdList = [406u] });
            AssertEqual(expectedBase, Field(all.ShopBaseInfoList, 406u, "Name"), $"{region ?? "en"} GetFixedShopAllInfo base name");
            AssertEqual(expectedShop, all.ClientShopList.Single(shop => shop.Id == 406u).Name, $"{region ?? "en"} GetFixedShopAllInfo shop name");
            AssertEqual(expectedShop, Call<GetShopInfoResponse>("GetShopInfo", new GetShopInfoRequest { Id = 406u }).ClientShop.Name,
                $"{region ?? "en"} GetShopInfo shop name");
            GetPurchaseListResponse list = Call<GetPurchaseListResponse>("GetPurchaseList",
                new GetPurchaseListRequest { UiTypeList = [(int)purchase["UiType"]!] });
            AssertEqual(expectedPack, Field(list.PurchaseInfoList, 90842u, "Name"), $"{region ?? "en"} GetPurchaseList name");
        }
    }
}
