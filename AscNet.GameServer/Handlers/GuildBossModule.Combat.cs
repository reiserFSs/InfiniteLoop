using System.Globalization;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.GameServer.Game;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.fuben;
using AscNet.Table.V2.share.guild.boss;
using AscNet.Table.V2.share.robot;
using MessagePack;
using Newtonsoft.Json.Linq;

namespace AscNet.GameServer.Handlers;

internal static partial class GuildBossModule
{
    private abstract record GuildBossAttemptPhase
    {
        private GuildBossAttemptPhase() { }
        public sealed record None : GuildBossAttemptPhase
        {
            public static readonly None Instance = new();
        }
        public sealed record Active(GuildBossAttemptState Attempt) : GuildBossAttemptPhase;
        public sealed record Settling(GuildBossAttemptState Attempt) : GuildBossAttemptPhase;
        public sealed record Settled(GuildBossAttemptState Attempt, byte[] SettleRequest, byte[] SettleData, bool Uploaded) : GuildBossAttemptPhase;
    }

    private static GuildBossAttemptPhase ProjectAttemptPhase(GuildBossAttemptState? attempt) => attempt switch
    {
        null => GuildBossAttemptPhase.None.Instance,
        { Settled: true } => new GuildBossAttemptPhase.Settled(attempt, attempt.SettleRequest, attempt.SettleData, attempt.Uploaded),
        { Uploaded: true } => new GuildBossAttemptPhase.Settling(attempt),
        _ => new GuildBossAttemptPhase.Active(attempt)
    };

    internal static bool IsCombatStage(uint stageId) =>
        Rows<GuildBossStageCatalogTable>().Any(row => row.StageId == stageId);

    internal static bool TryPreFight(Session session, PreFightRequest request, out PreFightResponse response)
    {
        response = new();
        if (!IsCombatStage(request.PreFightData.StageId)) return false;
        PreFightResponse prepared = new();
        try
        {
            Guild guild = GuildModule.RequireMembership(session);
            GuildModule.Commit(session, guild, mutation =>
            {
                EnsurePeriod(mutation);
                Require(!IsTemporarilyBanned(DateTimeOffset.UtcNow), 20063364);
                var input = request.PreFightData;
                GuildBossStageState selected = Stage(mutation, checked((int)input.StageId));
                if (selected.Type == 2 && !GuildModule.ConditionSatisfied(session, 7201, []))
                    throw new ServerCodeException("Guild boss high-zone level condition is not satisfied.", 20034003);
                GuildBossParticipantState participant = Participant(mutation);
                if (participant.Stages.Any(row => row.StageId != selected.StageId && row.UploadCount > 0
                    && mutation.Guild.Boss.Stages.Any(other => other.StageId == row.StageId && other.Type == selected.Type)))
                    throw new ServerCodeException("Another guild boss stage of this type was uploaded.", 20063309);
                if ((participant.Stages.SingleOrDefault(row => row.StageId == selected.StageId)?.UploadCount ?? 0)
                    >= ConfigInt("GuildBossStageUploadCount"))
                    throw new ServerCodeException("Guild boss upload limit reached.", 20063305);
                GuildBossPlayerState player = mutation.Player(session.player.PlayerData.Id).Boss;
                if (input.ChallengeCount is < 0 or > 1 || input.IsHasAssist || input.SpeedrunStageId != 0 || input.SelectAreaId != 0)
                    throw new ServerCodeException("Invalid guild boss battle request.", 20063300);
                input.ChallengeCount = 1;
                ValidateBossTeam(session, mutation.Guild, selected, input);
                if (ProjectAttemptPhase(player.Attempt) is GuildBossAttemptPhase.Active(var previous)
                    && previous.GuildId == mutation.Guild.Id
                    && previous.Period == mutation.Guild.Boss.Period && previous.StageId == input.StageId
                    && previous.CaptainPos == input.CaptainPos && previous.FirstFightPos == input.FirstFightPos
                    && previous.GeneralSkill == input.GeneralSkill
                    && previous.CardIds.SequenceEqual(input.CardIds!.Select(id => checked((int)id)))
                    && previous.RobotIds.SequenceEqual(input.RobotIds!) && previous.PreFightBytes.Length > 0)
                {
                    prepared = MessagePackSerializer.Deserialize<PreFightResponse>(previous.PreFightBytes);
                    return;
                }
                GuildBossAttemptState attempt = new()
                {
                    GuildId = mutation.Guild.Id, Period = mutation.Guild.Boss.Period, StageId = input.StageId,
                    FightId = Random.Shared.NextInt64(1, int.MaxValue), Seed = Random.Shared.NextInt64(0, (long)uint.MaxValue + 1),
                    StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), CaptainPos = input.CaptainPos,
                    FirstFightPos = input.FirstFightPos, GeneralSkill = input.GeneralSkill,
                    CardIds = input.CardIds!.Select(id => checked((int)id)).ToList(),
                    RobotIds = input.RobotIds!.ToList()
                };
                prepared.FightData = BuildBossFight(session, player, attempt, input);
                attempt.PreFightBytes = MessagePackSerializer.Serialize(prepared);
                player.Attempt = attempt;
            });
            session.BeginFight(new Fight(request, prepared.FightData.FightId));
        }
        catch (ServerCodeException exception) { prepared = new() { Code = exception.Code }; }
        catch (OverflowException) { prepared = new() { Code = 20063300 }; }
        response = prepared;
        return true;
    }

    private static void ValidateBossTeam(Session session, Guild guild, GuildBossStageState stage,
        PreFightRequest.PreFightRequestPreFightData input)
    {
        if (input.CardIds is null || input.RobotIds is null || input.CardIds.Count is < 1 or > 3
            || input.CardIds.Count != input.RobotIds.Count || input.CaptainPos < 1 || input.FirstFightPos < 1
            || input.CaptainPos > input.CardIds.Count || input.FirstFightPos > input.CardIds.Count)
            throw new ServerCodeException("Invalid guild boss team.", 20004003);
        HashSet<int> characters = [];
        for (int slot = 0; slot < input.CardIds.Count; slot++)
        {
            int card = checked((int)input.CardIds[slot]);
            int robot = input.RobotIds[slot];
            if (robot < 0 || (card != 0 && robot != 0))
                throw new ServerCodeException("Invalid guild boss slot.", 20004003);
            if (card == 0 && robot == 0) continue;
            int character = card;
            if (robot != 0)
            {
                if (!guild.Boss.Robots.Any(row => row.Type == stage.Type && row.RobotIds.Contains(robot)))
                    throw new ServerCodeException("Guild boss robot is not available this week.", 20063299);
                character = Rows<RobotTable>().SingleOrDefault(row => row.Id == robot)?.CharacterId
                    ?? throw new ServerCodeException("Guild boss robot does not exist.", 20063298);
            }
            else if (!session.character.Characters.Any(row => row.Id == card))
                throw new ServerCodeException("Guild boss character is not owned.", 20004003);
            if (!characters.Add(character)) throw new ServerCodeException("Duplicate guild boss character.", 20004003);
        }
        if (characters.Count == 0
            || (input.CardIds[input.CaptainPos - 1] == 0 && input.RobotIds[input.CaptainPos - 1] == 0)
            || (input.CardIds[input.FirstFightPos - 1] == 0 && input.RobotIds[input.FirstFightPos - 1] == 0))
            throw new ServerCodeException("Guild boss captain or first fighter is absent.", 20004003);
    }

    private static PreFightResponse.PreFightResponseFightData BuildBossFight(Session session, GuildBossPlayerState player,
        GuildBossAttemptState attempt, PreFightRequest.PreFightRequestPreFightData input)
    {
        StageTable stage = Rows<StageTable>().SingleOrDefault(row => row.StageId == attempt.StageId)
            ?? throw new ServerCodeException("Guild boss stage is missing.", 20063297);
        StageLevelControlTable? levelControl = Rows<StageLevelControlTable>()
            .Where(row => row.StageId == attempt.StageId)
            .MinBy(row => Math.Abs((long)session.player.PlayerData.Level - row.MaxLevel));
        PreFightResponse.PreFightResponseFightData data = new()
        {
            FightId = checked((uint)attempt.FightId), Seed = checked((uint)attempt.Seed), StageId = checked((uint)attempt.StageId),
            RebootId = stage.RebootId ?? 0, PassTimeLimit = stage.PassTimeLimit ?? 0,
            MonsterLevel = levelControl?.MonsterLevel ?? [],
            NormalEventIds = stage.NormalEventId.Select(id => (dynamic)id).ToList(),
            Restartable = Convert.ToInt32(stage.Restartable) != 0
        };
        foreach (int skillId in player.FightStyle.EffectedSkillId.Concat(Rows<GuildBossFightStyleSkillTable>()
            .Where(row => row.Style == player.FightStyle.StyleId && row.IsPermanent is > 0).Select(row => row.Id)).Distinct())
        {
            var skill = Rows<GuildBossFightStyleSkillTable>().SingleOrDefault(row => row.Id == skillId && row.Style == player.FightStyle.StyleId)
                ?? throw new ServerCodeException("Guild boss fight style is invalid.", 20063300);
            data.EventIds.AddRange(skill.FightEventId.Select(id => (dynamic)id));
        }
        PreFightResponse.PreFightResponseFightData.PreFightResponseFightDataRoleData role = new()
        {
            Id = checked((uint)session.player.PlayerData.Id), Camp = 1, Name = session.player.PlayerData.Name,
            CaptainIndex = attempt.CaptainPos - 1, FirstFightPos = attempt.FirstFightPos - 1,
            EnterCgIndex = input.EnterCgIndex - 1, SettleCgIndex = input.SettleCgIndex - 1, NpcData = []
        };
        for (int slot = 0; slot < attempt.CardIds.Count; slot++)
        {
            int card = attempt.CardIds[slot], robotId = attempt.RobotIds[slot];
            if (card == 0 && robotId == 0)
            {
                attempt.CharacterHeadInfoList.Add(new());
                continue;
            }
            CharacterData character;
            IReadOnlyList<EquipData> equips;
            int weaponFashion;
            if (robotId != 0)
            {
                RobotTable robot = Rows<RobotTable>().Single(row => row.Id == robotId);
                var deployment = FightModule.BuildRobotDeployment(robot);
                character = deployment.Character;
                equips = deployment.Equips;
                weaponFashion = robot.WeaponFashion ?? 0;
            }
            else
            {
                character = session.character.Characters.Single(row => row.Id == card);
                equips = session.character.Equips.Where(equip => equip.CharacterId == checked((uint)card)).ToList();
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                weaponFashion = session.character.WeaponFashions.FirstOrDefault(row =>
                    (row.ExpireTime == 0 || row.ExpireTime > now) && row.UseCharacterList.Contains(card))?.Id ?? 0;
            }
            attempt.CharacterHeadInfoList.Add(new()
            {
                HeadFashionId = character.CharacterHeadInfo?.HeadFashionId ?? character.FashionId,
                HeadFashionType = character.CharacterHeadInfo?.HeadFashionType ?? 0
            });
            role.NpcData[slot] = new
            {
                Character = character, Equips = equips, WeaponFashionId = weaponFashion, EventIds = Array.Empty<int>(),
                Partner = robotId == 0 ? session.character.Partners.FirstOrDefault(row => row.CharacterId == character.Id) : null,
                IsRobot = robotId != 0, RobotId = robotId, IsNpc = false,
                CharacterCareer = Rows<CharacterTable>().Single(row => row.Id == character.Id).Career,
                CharacterSkillPlus = robotId != 0 ? new Dictionary<int, int>() : FightModule.BuildCharacterSkillPlus(session, character),
                MagicIds = new Dictionary<int, int>()
            };
        }
        var deployed = role.NpcData.Values.Select(npc => (CharacterData)npc.Character).ToArray();
        foreach (dynamic npc in role.NpcData.Values)
            foreach (var magic in FightModule.BuildCharacterMagicIds(deployed, (CharacterData)npc.Character))
                npc.MagicIds.Add(magic.Key, magic.Value);
        if (input.GeneralSkill > 0
            && Convert.ToInt32(stage.IsBanGeneralSkill) == 0
            && FightModule.IsValidGeneralSkill(input.GeneralSkill, deployed))
            data.EventIds.AddRange(FightModule.GeneralSkillFightEventIds(input.GeneralSkill, deployed));
        data.RoleData.Add(role);
        return data;
    }

    internal static bool TrySettleFight(Session session, FightSettleResult result, out FightSettleResponse response)
    {
        response = new();
        GuildBossAttemptState? pending = session.player.GuildState.Boss.Attempt;
        if (!IsCombatStage(result.StageId) && (pending is null || pending.FightId != result.FightId)) return false;
        FightSettleResponse settled = new();
        try
        {
            Guild guild = GuildModule.RequireMembership(session);
            GuildModule.Commit(session, guild, mutation =>
            {
                EnsurePeriod(mutation);
                Require(!IsTemporarilyBanned(DateTimeOffset.UtcNow), 20063364);
                GuildBossAttemptPhase phase = ProjectAttemptPhase(mutation.Player(session.player.PlayerData.Id).Boss.Attempt);
                GuildBossAttemptState attempt = phase switch
                {
                    GuildBossAttemptPhase.Active(var a) => a,
                    GuildBossAttemptPhase.Settling(var a) => a,
                    GuildBossAttemptPhase.Settled(var a, _, _, _) => a,
                    _ => throw new ServerCodeException("Guild boss attempt is missing.", 20063300)
                };
                Stage(mutation, checked((int)result.StageId));
                if (attempt.GuildId != mutation.Guild.Id || attempt.Period != mutation.Guild.Boss.Period
                    || attempt.StageId != result.StageId || attempt.FightId != result.FightId || attempt.FightId == 0)
                    throw new ServerCodeException("Guild boss settlement does not match the attempt.", 20063300);
                byte[] requestBytes = MessagePackSerializer.Serialize(result);
                if (phase is GuildBossAttemptPhase.Settled(_, var settleRequest, var settleData, _))
                {
                    if (!settleRequest.AsSpan().SequenceEqual(requestBytes))
                        throw new ServerCodeException("Guild boss settlement changed after acceptance.", 20063304);
                    settled = MessagePackSerializer.Deserialize<FightSettleResponse>(settleData);
                    return;
                }
                if (phase is GuildBossAttemptPhase.Settling)
                    throw new ServerCodeException("Guild boss attempt has already been uploaded.", 20063304);
                GuildBossAttemptPhase.Settling settling = new(attempt);
                ValidateBossResult(session, settling.Attempt, result);
                long frames = checked(result.SettleFrame - result.StartFrame - result.PauseFrame - result.ExSkillPauseFrame);
                if (frames < 0 || frames / 20 > int.MaxValue) throw new ServerCodeException("Invalid guild boss duration.", 20063304);
                double ratio = ConfigDouble("GuildBossScoreCollectionRatio");
                if (!double.IsFinite(ratio) || ratio <= 0) throw new ServerCodeException("Guild boss score rule is invalid.", 20063301);
                // This local raw-damage validation cap is independent of provisional retail-observed scoring.
                // DPS consistency is not authoritative combat simulation or anti-cheat.
                decimal maximumDamage = decimal.Floor(mutation.Guild.Boss.HpMax / (decimal)ratio);
                if (result.TotalDamage > maximumDamage)
                    throw new ServerCodeException("Guild boss damage exceeds the local period bound.", 20063304);
                // Provisional retail-observed scoring policy; partial HP uses the existing fractional double percentage.
                const long baseScore = 140_000;
                const long hpMaxScore = 10_000;
                long damageScore = result.TotalDamage / 30;
                double hpLeftPer = BossTeamHp(attempt, result);
                long hpScore = checked((long)Math.Floor(hpLeftPer * 100));
                long totalScore = checked(baseScore + damageScore + hpScore);
                GuildBossParticipantState participant = Participant(mutation);
                long best = participant.Stages.SingleOrDefault(row => row.StageId == result.StageId)?.Score ?? 0;
                long scoreImprovement = Math.Max(0, totalScore - best);
                _ = checked(mutation.Guild.Boss.GuildScoreSumBest + scoreImprovement);
                int contribution = scoreImprovement > 0 ? GuildBossContributionForScoreImprovement(scoreImprovement) : 0;
                if (contribution > 0)
                {
                    Guild guildState = mutation.Guild;
                    GuildMemberState memberState = guildState.Members[session.player.PlayerData.Id];
                    _ = checked(memberState.WeekContribute + contribution);
                    _ = checked(memberState.TotalContribute + contribution);
                    _ = checked(memberState.ActiveContribute + contribution);
                    _ = checked(guildState.ContributeLeft + contribution);
                    _ = checked(guildState.GiftContribute + contribution);
                    long contributionDay = GuildModule.DailyPeriod(DateTimeOffset.UtcNow);
                    _ = checked(guildState.ContributionDays.GetValueOrDefault(contributionDay) + contribution);
                    GuildContributionDay? memberDay = guildState.MemberContributionDays
                        .FirstOrDefault(row => row.PlayerId == session.player.PlayerData.Id && row.Day == contributionDay);
                    if (memberDay is not null) _ = checked(memberDay.Count + contribution);
                }
                bool won = result.IsWin && !result.IsForceExit;
                attempt.Result = new()
                {
                    Damage = result.TotalDamage, Base = baseScore, DamageScore = damageScore, TotalScore = totalScore,
                    TotalHighScore = best, HpLeftPer = hpLeftPer, HpScore = hpScore, HpMaxScore = hpMaxScore,
                    UseTime = checked((int)(frames / 20))
                };
                attempt.Won = won;
                attempt.Settled = true;
                settled.Settle = new()
                {
                    IsWin = won, StageId = result.StageId, LeftTime = checked((int)result.LeftTime),
                    NpcHpInfo = result.NpcHpInfo, ChallengeCount = 1, GuildBossFightResult = attempt.Result
                };
                attempt.SettleRequest = requestBytes;
                attempt.SettleData = MessagePackSerializer.Serialize(settled);
            });
            session.ClearActiveFight();
        }
        catch (ServerCodeException exception)
        {
            Server.log.Warn($"Guild siege settlement rejected: code={exception.Code}, reason={exception.Message}, "
                + $"frames={result.StartFrame}/{result.SettleFrame}/{result.PauseFrame}/{result.ExSkillPauseFrame}, "
                + $"leftTime={result.LeftTime}, rebootCount={result.RebootCount}, "
                + $"damage={result.TotalDamage}, highestDamage={result.HighestDamage}, "
                + $"damaged={result.TotalDamaged}, cure={result.TotalCure}, "
                + $"playerCount={result.PlayerIds?.Length ?? 0}, dpsCount={result.NpcDpsTable?.Count ?? 0}, "
                + $"isWin={result.IsWin}, forceExit={result.IsForceExit}.");
            settled = new() { Code = exception.Code };
        }
        catch (OverflowException)
        {
            Server.log.Warn("Guild siege settlement rejected: code=20063304, reason=numeric overflow.");
            settled = new() { Code = 20063304 };
        }
        response = settled;
        return true;
    }

    private static HashSet<int> BossCharacters(GuildBossAttemptState attempt) => attempt.CardIds
        .Select((card, slot) => card != 0 ? card : attempt.RobotIds[slot] == 0 ? 0
            : Rows<RobotTable>().Single(row => row.Id == attempt.RobotIds[slot]).CharacterId)
        .Where(id => id != 0).ToHashSet();

    private static void ValidateBossResult(Session session, GuildBossAttemptState attempt, FightSettleResult result)
    {
        if (result.StartFrame < 0 || result.SettleFrame < result.StartFrame || result.PauseFrame < 0 || result.ExSkillPauseFrame < 0
            || result.TotalDamage < 0 || result.HighestDamage < 0 || result.HighestDamage > result.TotalDamage
            || result.TotalDamaged < 0 || result.TotalCure < 0
            // The native countdown is signed: untimed stages carry no timer, and a siege stage extends its timer as
            // battle score thresholds are reached, so a long fight settles below the authored PassTimeLimit.
            // Only the int bound is enforced because :241 narrows LeftTime with checked((int)...).
            || result.LeftTime is < int.MinValue or > int.MaxValue
            || result.RebootCount != 0 || (result.PlayerIds is { Length: > 0 }
                && (result.PlayerIds.Length != 1 || result.PlayerIds[0] != session.player.PlayerData.Id)))
            throw new ServerCodeException("Invalid guild boss settlement bounds.", 20063304);
        HashSet<int> characters = BossCharacters(attempt);
        if (result.NpcHpInfo is null || !characters.SetEquals(result.NpcHpInfo.Values.Where(row => row.Type == 1).Select(row => row.CharacterId))
            || result.NpcHpInfo.Values.Count(row => row.Type == 1) != characters.Count)
            throw new ServerCodeException("Guild boss settlement team changed.", 20063300);
        if (result.NpcDpsTable is null)
            throw new ServerCodeException("Guild boss damage records are missing.", 20063304);
        long damage = 0;
        HashSet<int> damageCharacters = [];
        foreach (NpcDpsTable npc in result.NpcDpsTable.Values)
        {
            if (npc.DamageTotal < 0 || npc.DamageNormal < 0 || npc.DamageMagic is null || npc.DamageMagic.Any(value => value < 0))
                throw new ServerCodeException("Invalid guild boss damage record.", 20063304);
            // Native DPS records have no Type field; their owner and deployed character identify the team.
            if (npc.RoleId == 0 && npc.CharacterId == 0) continue;
            if (!characters.Contains(npc.CharacterId) || npc.RoleId != session.player.PlayerData.Id || !damageCharacters.Add(npc.CharacterId))
                throw new ServerCodeException("Guild boss damage team changed.", 20063300);
            damage = checked(damage + npc.DamageTotal);
        }
        // Native XFightResult.OnDamage adds to TotalDamage only when the raw launcher has a Role, but credits
        // DamageTotal to the launcher's owner (RecordNpc[7] chain) on the player camp, so summon damage lands in
        // the owning character's DPS row without counting toward TotalDamage. Only TotalDamage <= DPS sum holds.
        if (damage < result.TotalDamage)
            throw new ServerCodeException($"Guild boss total damage exceeds deployed character damage: reported={result.TotalDamage}, recorded={damage}.", 20063304);
    }

    private static double BossTeamHp(GuildBossAttemptState attempt, FightSettleResult result)
    {
        double total = 0;
        foreach (NpcHp npc in result.NpcHpInfo.Values.Where(row => row.Type == 1))
        {
            if (npc.AttrTable is null || !npc.AttrTable.TryGetValue(1, out dynamic? attribute))
                throw new ServerCodeException("Guild boss character HP is missing.", 20063304);
            object value = attribute;
            var map = value as System.Collections.IDictionary;
            object? current = map?["Value"], maximum = map?["MaxValue"];
            if (value is JObject json) { current = json["Value"]; maximum = json["MaxValue"]; }
            if (current is null || maximum is null)
                throw new ServerCodeException("Guild boss character HP is missing.", 20063304);
            double hp, max;
            try { hp = Convert.ToDouble(current, CultureInfo.InvariantCulture); max = Convert.ToDouble(maximum, CultureInfo.InvariantCulture); }
            catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
            { throw new ServerCodeException("Guild boss character HP is invalid.", 20063304); }
            if (!double.IsFinite(hp) || !double.IsFinite(max) || max <= 0 || hp < 0 || hp > max)
                throw new ServerCodeException("Guild boss character HP is invalid.", 20063304);
            total += hp / max * 100;
        }
        return total / BossCharacters(attempt).Count;
    }
    private static int GuildBossContributionForScoreImprovement(long scoreImprovement) =>
        checked((int)Math.Floor(scoreImprovement * ConfigDouble("GuildBossScoreContributeRatio")));


    internal static void OnMembershipChanged(long uid)
    {
        Session? session = Server.Instance.SessionFromUID(uid);
        GuildBossAttemptState? attempt = session?.player.GuildState.Boss.Attempt;
        if (session is null || attempt is null) return;
        Guild? guild = GuildModule.FindMembership(uid);
        if (guild is not null && guild.Id == attempt.GuildId && GuildModule.Rank(guild, uid) is >= 1 and <= 4) return;
        if (session.fight?.FightId == attempt.FightId) session.ClearActiveFight();
    }
}
