using System.Net;
using System.Reflection;
using AscNet.Common.Util;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.lotto;
using Microsoft.AspNetCore.Builder;
using Newtonsoft.Json.Linq;

namespace AscNet.Test;

internal partial class Program
{
    private static async Task ValidateSelfChoiceLottoScrollNotice()
    {
        const string expectedPicAddr = "client/notice/pic/6a84ca08f1b4a116f3176928.png";
        string notice470Root = Path.GetDirectoryName(ResourcePath("Configs", "Notices", "4.7.0", "ScrollPicNotice.json"))!;
        string notice490Root = Path.GetDirectoryName(ResourcePath("Configs", "Notices", "4.9.0", "ScrollPicNotice.json"))!;
        JObject raw470 = JObject.Parse(File.ReadAllText(Path.Combine(notice470Root, "ScrollPicNotice.json")));
        JObject raw490 = JObject.Parse(File.ReadAllText(Path.Combine(notice490Root, "ScrollPicNotice.json")));
        byte[] expectedBannerBytes = File.ReadAllBytes(Path.Combine(notice470Root, expectedPicAddr));

        Type controller = Type.GetType("AscNet.SDKServer.Controllers.ConfigController, AscNet.SDKServer", throwOnError: true)!;
        MethodInfo appendBanners = RequiredMethod(controller, "AppendOpenSelfChoiceLottoBanners",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
            [typeof(string), typeof(string), typeof(DateTimeOffset)]);
        string Append(string fixture, string version, DateTimeOffset now) =>
            (string)appendBanners.Invoke(null, [fixture, version, now])!;

        // Every official 4.7.0 ScrollPicNotice picture must exist on disk and serve byte-exact.
        await using WebApplication app = CreateConfigControllerTestApp();
        await app.StartAsync();
        try
        {
            using HttpClient client = new() { BaseAddress = new Uri(BoundAddress(app)) };
            foreach (JObject entry in raw470.Value<JArray>("Content")!.Cast<JObject>())
            {
                string picAddr = RequiredNonEmptyString(entry, "PicAddr", "4.7 ScrollPicNotice content");
                string localPath = Path.Combine(notice470Root, picAddr);
                if (!File.Exists(localPath))
                    throw new FileNotFoundException($"4.7 ScrollPicNotice image missing: {picAddr}", localPath);
                using HttpResponseMessage pic = await client.GetAsync("/prod/" + picAddr);
                AssertEqual(HttpStatusCode.OK, pic.StatusCode, $"4.7 picture {picAddr}");
                AssertEqual("image/png", pic.Content.Headers.ContentType?.MediaType, $"4.7 picture media type {picAddr}");
                byte[] servedBytes = await pic.Content.ReadAsByteArrayAsync();
                AssertEqual(true, servedBytes.AsSpan().SequenceEqual(File.ReadAllBytes(localPath)), $"4.7 picture bytes {picAddr}");
            }

            // In 7.0+ retail, LottoPrimary Id=5 has TimeId=0 (closed), so no dead Fleeting Memories banner is appended.
            LottoPrimaryTable selfChoicePrimary = TableReaderV2.Parse<LottoPrimaryTable>()
                .Single(row => row.Id == 5 && row.LottoIdList.Count >= 2);
            if ((selfChoicePrimary.TimeId ?? 0) == 0)
            {
                string raw490Closed = File.ReadAllText(Path.Combine(notice490Root, "ScrollPicNotice.json"));
                string closedServed = await client.GetStringAsync(
                    "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.9.0/ScrollPicNotice.json");
                AssertEqual(raw490Closed, closedServed, "closed 7.0 LottoPrimary TimeId=0 omits Fleeting Memories banner");
            }
            using RetailTimeIdScope selfChoiceNoticeScope = (selfChoicePrimary.TimeId ?? 0) == 0
                ? new RetailTimeIdScope("TimeId", 49501, [selfChoicePrimary])
                : new RetailTimeIdScope("TimeId", selfChoicePrimary.TimeId!.Value, [selfChoicePrimary]);

            // Live 4.9.0, 4.9.1, 4.8.0 and non-EN 4.9.0 ScrollPicNotice endpoints expose Fleeting Memories (SkipId 90033).
            DateTimeOffset now = DateTimeOffset.UtcNow;
            (long expectedBegin, long expectedEnd) = ActivityScheduleService.ClientWindow(0, ActivityScheduleService.UnboundedEnd, now);
            foreach (string endpoint in new[]
            {
                "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.9.0/ScrollPicNotice.json",
                "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.9.1/ScrollPicNotice.json",
                "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.8.0/ScrollPicNotice.json",
                "/prod/client/notice/config/KaWGXt8A8wm5iqm5/com.kurogame.punishing.grayraven.tw/4.9.0/ScrollPicNotice.json",
                "/prod/client/notice/config/vxUrzyBXEyY1L5T8/com.kurogame.punishing.grayraven.kr/4.9.0/ScrollPicNotice.json",
                "/prod/client/notice/config/u6ubWH4wy50y8LDz/com.kurogame.punishing.grayraven.jp/4.9.0/ScrollPicNotice.json",
                "/prod/client/notice/config/tAWC541FSRl5WHwq/com.kurogame.haru.kuro/4.9.0/ScrollPicNotice.json",
            })
            {
                JObject served = JObject.Parse(await client.GetStringAsync(endpoint));
                JObject banner = served.Value<JArray>("Content")!.Cast<JObject>()
                    .Single(entry => entry.Value<string>("JumpType") == "2" && entry.Value<string>("JumpAddr") == "90033");
                AssertEqual(expectedPicAddr, banner.Value<string>("PicAddr"), $"{endpoint} Fleeting Memories PicAddr");
                AssertEqual("1", banner.Value<string>("PicType"), $"{endpoint} Fleeting Memories PicType");
                AssertEqual(5, banner.Value<int>("Interval"), $"{endpoint} Fleeting Memories Interval");
                AssertEqual(expectedBegin, banner.Value<long>("BeginTime"), $"{endpoint} Fleeting Memories BeginTime");
                AssertEqual(expectedEnd, banner.Value<long>("EndTime"), $"{endpoint} Fleeting Memories EndTime");
                AssertEqual(true, banner["AppearanceDay"] is JArray { Count: 0 }, $"{endpoint} AppearanceDay");
                AssertEqual(true, banner["AppearanceCondition"] is JArray { Count: 0 }, $"{endpoint} AppearanceCondition");
                AssertEqual(true, banner["DisappearanceCondition"] is JArray { Count: 0 }, $"{endpoint} DisappearanceCondition");
                AssertEqual(true, banner["AppearanceTime"] is JArray { Count: 0 }, $"{endpoint} AppearanceTime");
            }

            // Banner image serves byte-exact via AscNet's notice pic route.
            using HttpResponseMessage bannerResponse = await client.GetAsync("/prod/" + expectedPicAddr);
            AssertEqual(HttpStatusCode.OK, bannerResponse.StatusCode, "Fleeting Memories banner image status");
            AssertEqual("image/png", bannerResponse.Content.Headers.ContentType?.MediaType, "Fleeting Memories banner image Content-Type");
            AssertEqual(true, (await bannerResponse.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(expectedBannerBytes),
                "Fleeting Memories banner image bytes");

            // Distinct clocks derive distinct unbounded ClientWindow bounds.
            string raw490Text = File.ReadAllText(Path.Combine(notice490Root, "ScrollPicNotice.json"));
            DateTimeOffset dec = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
            DateTimeOffset feb = new(2027, 2, 15, 12, 0, 0, TimeSpan.Zero);
            JObject decBanner = JObject.Parse(Append(raw490Text, "4.9.0", dec))
                .Value<JArray>("Content")!.Cast<JObject>().Single(e => e.Value<string>("JumpAddr") == "90033");
            JObject febBanner = JObject.Parse(Append(raw490Text, "4.9.0", feb))
                .Value<JArray>("Content")!.Cast<JObject>().Single(e => e.Value<string>("JumpAddr") == "90033");
            AssertEqual(ActivityScheduleService.ClientWindow(0, ActivityScheduleService.UnboundedEnd, dec).Start,
                decBanner.Value<long>("BeginTime"), "Dec clock BeginTime");
            AssertEqual(ActivityScheduleService.ClientWindow(0, ActivityScheduleService.UnboundedEnd, feb).Start,
                febBanner.Value<long>("BeginTime"), "Feb clock BeginTime");
            AssertEqual(true, decBanner.Value<long>("BeginTime") != febBanner.Value<long>("BeginTime"),
                "distinct clocks produce distinct banner windows");

            // Bounded schedule override is forwarded verbatim; expired override omits the banner cleanly.
            IReadOnlyList<ActivityScheduleEntry> savedOverrides = ActivityScheduleService.TestEntries;
            try
            {
                const long boundedStart = 1800000000;
                const long boundedEnd = 1802000000;
                ActivityScheduleService.TestEntries = [new ActivityScheduleEntry(49501, boundedStart, boundedEnd, "test:bounded")];
                JObject bounded = JObject.Parse(Append(raw490Text, "4.9.0", DateTimeOffset.FromUnixTimeSeconds(1800500000)))
                    .Value<JArray>("Content")!.Cast<JObject>().Single(e => e.Value<string>("JumpAddr") == "90033");
                AssertEqual(boundedStart, bounded.Value<long>("BeginTime"), "bounded schedule BeginTime");
                AssertEqual(boundedEnd, bounded.Value<long>("EndTime"), "bounded schedule EndTime");

                ActivityScheduleService.TestEntries = [new ActivityScheduleEntry(49501, 1, 2, "test:expired")];
                string expiredServed = await client.GetStringAsync(
                    "/prod/client/notice/config/clEoudH0zUSDQsQa/com.kurogame.punishing.grayraven.en/4.9.0/ScrollPicNotice.json");
                AssertEqual(raw490Text, expiredServed, "expired 49501 schedule omits Fleeting Memories banner");
            }
            finally
            {
                ActivityScheduleService.TestEntries = savedOverrides;
            }

            // Idempotency: during 4.7's original window no duplicate is added; after expiry an active banner is appended.
            string raw470Text = File.ReadAllText(Path.Combine(notice470Root, "ScrollPicNotice.json"));
            string duringOriginal47 = Append(raw470Text, "4.7.0", new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
            AssertEqual(raw470Text, duringOriginal47, "active 4.7.0 Fleeting Memories entry is not duplicated");
            JArray afterOriginal47 = JObject.Parse(Append(raw470Text, "4.7.0", dec)).Value<JArray>("Content")!;
            AssertEqual(raw470.Value<JArray>("Content")!.Count + 1, afterOriginal47.Count,
                "expired 4.7.0 Fleeting Memories entry gets an active replacement");

            // Version gate: pre-4.7 fixtures are untouched.
            string raw460Text = File.ReadAllText(ResourcePath("Configs", "Notices", "4.6.0", "ScrollPicNotice.json"));
            AssertEqual(raw460Text, Append(raw460Text, "4.6.0", dec), "4.6.0 ScrollPicNotice stays untouched");
            AssertEqual(raw490Text, Append(raw490Text, "4.5.0", dec), "4.5.0 ScrollPicNotice stays untouched");
        }
        finally
        {
            await app.StopAsync();
        }
    }
}
