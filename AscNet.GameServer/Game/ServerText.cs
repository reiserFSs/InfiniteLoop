using AscNet.Common.Util;

namespace AscNet.GameServer.Game;

/// <summary>
/// Fixed texts the server itself writes into pushes and mails, per client region (JP/TW/KR/CN translations; any other region keeps EN).
/// Names of shops and packages are data and live in Resources/regions/&lt;region&gt;/Configs (<see cref="RegionText"/>).
/// </summary>
internal static class ServerText
{
    private static string Pick(string? region, string en, string jp, string tw, string kr, string cn) => region switch
    {
        "jp" => jp, "tw" => tw, "kr" => kr, "cn" => cn, _ => en
    };

    public static string Lucia(string? region) =>
        Pick(region, "System - Lucia", "システム - ルシア", "系統 - 露西亞", "시스템 - 루시아", "系统 - 露西亚");

    public static string LoginGreeting(string? region, string player, string freeNotice) => Pick(region,
        $"Hello {player}! {freeNotice}\n\nTry '/help' to get started",
        $"こんにちは、{player}さん!{freeNotice}\n\n「/help」で始めましょう",
        $"你好,{player}!{freeNotice}\n\n輸入「/help」開始使用",
        $"안녕하세요, {player}님! {freeNotice}\n\n'/help'를 입력해 시작하세요",
        $"你好,{player}!{freeNotice}\n\n输入“/help”开始使用");

    public static string StrongholdSender(string? region) =>
        Pick(region, "Norman Revival Plan", "ノーマン復興計画", "諾曼復興計畫", "노먼 부흥 계획", "诺曼复兴计划");

    public static string StrongholdResultTitle(string? region) => Pick(region,
        "Norman Revival Plan results", "ノーマン復興計画 結果", "諾曼復興計畫 結算", "노먼 부흥 계획 결과", "诺曼复兴计划 结算");

    public static string StrongholdUnclaimedTitle(string? region) => Pick(region,
        "Norman Revival Plan unclaimed rewards", "ノーマン復興計画 未受取の報酬", "諾曼復興計畫 未領取獎勵",
        "노먼 부흥 계획 미수령 보상", "诺曼复兴计划 未领取奖励");

    public static string StrongholdUnclaimedReward(string? region, string desc) => Pick(region,
        $"Unclaimed reward: {desc}", $"未受取の報酬:{desc}", $"未領取的獎勵:{desc}", $"미수령 보상: {desc}", $"未领取的奖励:{desc}");

    public static string StrongholdCycleResult(string? region, int cycle, int finished, int ore) => Pick(region,
        $"Cycle {cycle} complete. Stages cleared: {finished}. Ore earned: {ore}.",
        $"サイクル{cycle}が完了しました。クリアしたステージ:{finished}。獲得した鉱石:{ore}。",
        $"第{cycle}週期已完成。通關關卡數:{finished}。獲得礦石:{ore}。",
        $"사이클 {cycle} 완료. 클리어한 스테이지: {finished}. 획득한 광석: {ore}.",
        $"第{cycle}周期已完成。通关关卡数:{finished}。获得矿石:{ore}。");
}
