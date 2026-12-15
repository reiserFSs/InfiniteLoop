using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Table.V2.share.dlcworld.dlcrelink;

namespace AscNet.GameServer.Handlers;

public static partial class DlcRelinkModule
{
    [RequestPacketHandler("DlcRelinkSwitchStyleTypeRequest")]
    public static void HandleSwitchStyleType(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSwitchStyleTypeRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkSwitchStyleTypeResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (req.CharacterId <= 0 || !state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkSwitchStyleTypeResponse { Code = CodeRelinkCharacterDataNotFound }, packet.Id);
            return;
        }

        int configId = req.CharacterId * 10 + req.StyleType;
        if (req.StyleType <= 0 || !CharactersByConfigId.Value.TryGetValue(configId, out var styleCfg))
        {
            session.SendResponse(new DlcRelinkSwitchStyleTypeResponse { Code = CodeRelinkCharacterNotExistStyleType }, packet.Id);
            return;
        }

        if (ch.StyleType == req.StyleType)
        {
            session.SendResponse(new DlcRelinkSwitchStyleTypeResponse { Code = CodeRelinkSameStyleTypeError }, packet.Id);
            return;
        }

        if (styleCfg.Condition is > 0 && !IsConditionSatisfied(session, state, styleCfg.Condition.Value))
        {
            session.SendResponse(new DlcRelinkSwitchStyleTypeResponse { Code = CodeRelinkCharacterStyleLocked }, packet.Id);
            return;
        }

        ch.StyleType = req.StyleType;
        EnsureCharacterTrees(ch);
        session.player.Save();

        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkSwitchStyleTypeResponse
        {
            Code = CodeSuccess,
            CharacterId = ch.CharacterId,
            StyleType = ch.StyleType
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkSwitchBattleCharacterRequest")]
    public static void HandleSwitchBattleCharacter(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSwitchBattleCharacterRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkSwitchBattleCharacterResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (req.Id <= 0 || !state.Characters.TryGetValue(req.Id, out var ch))
        {
            session.SendResponse(new DlcRelinkSwitchBattleCharacterResponse { Code = CodeRelinkNotExistCharacterId }, packet.Id);
            return;
        }

        int style1ConfigId = req.Id * 10 + 1;
        if (CharactersByConfigId.Value.TryGetValue(style1ConfigId, out var style1Cfg)
            && style1Cfg.Condition is > 0
            && !IsConditionSatisfied(session, state, style1Cfg.Condition.Value))
        {
            session.SendResponse(new DlcRelinkSwitchBattleCharacterResponse { Code = CodeRelinkCharacterStyleLocked }, packet.Id);
            return;
        }

        state.FightCharacterId = ch.CharacterId;
        session.player.Save();

        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkSwitchBattleCharacterResponse
        {
            Code = CodeSuccess,
            CharacterId = ch.CharacterId
        }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkSetEmojiWheelRequest")]
    public static void HandleSetEmojiWheel(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkSetEmojiWheelRequest>();
        var state = EnsureState(session.player, Clock(), out _);
        var ids = req.EmojiWheelIds ?? new List<int>();
        int maxCount = ActiveActivity.EmojiWheelMaxCount > 0 ? ActiveActivity.EmojiWheelMaxCount : 8;

        if (ids.Count > maxCount)
        {
            session.SendResponse(new DlcRelinkSetEmojiWheelResponse { Code = CodeRelinkEmojiWheelOverLimit }, packet.Id);
            return;
        }

        var seen = new HashSet<int>();
        foreach (int id in ids)
        {
            if (id == 0)
                continue;
            if (!TextEmojis.Value.ContainsKey(id))
            {
                session.SendResponse(new DlcRelinkSetEmojiWheelResponse { Code = CodeRelinkEmojiNotExist }, packet.Id);
                return;
            }
            if (!seen.Add(id))
            {
                session.SendResponse(new DlcRelinkSetEmojiWheelResponse { Code = CodeRelinkEmojiWheelRepeat }, packet.Id);
                return;
            }
        }

        state.EmojiWheelIds = new List<int>(ids);
        session.player.Save();

        session.SendResponse(new DlcRelinkSetEmojiWheelResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkUseExpBooksRequest")]
    public static void HandleUseExpBooks(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkUseExpBooksRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (req.CharacterId <= 0 || !state.Characters.TryGetValue(req.CharacterId, out var ch))
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkCharacterNotExist }, packet.Id);
            return;
        }

        int maxLevel = CharacterMaxLevels.Value.GetValueOrDefault(req.CharacterId, 100);
        if (ch.Level >= maxLevel)
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkCharacterReachMaxLevel }, packet.Id);
            return;
        }

        if (req.ExpBooks is null || req.ExpBooks.Count == 0)
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkInvalidExpBook }, packet.Id);
            return;
        }

        long totalInputExp = 0;
        var validBooks = new List<(int ItemId, int Count, int ExpPerBook)>();
        foreach (var (itemId, count) in req.ExpBooks)
        {
            if (count <= 0)
                continue;
            if (!RelinkItemsTable.Value.TryGetValue(itemId, out var itemCfg)
                || itemCfg.Type != ItemTypeExpBook
                || itemCfg.Params is null
                || itemCfg.Params.Count == 0
                || itemCfg.Params[0] <= 0)
            {
                session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkInvalidExpBook }, packet.Id);
                return;
            }

            int owned = state.RelinkItems.GetValueOrDefault(itemId, 0);
            if (owned < count)
            {
                session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkExpBookNotEnough }, packet.Id);
                return;
            }

            validBooks.Add((itemId, count, itemCfg.Params[0]));
            totalInputExp += (long)itemCfg.Params[0] * count;
        }

        if (validBooks.Count == 0 || totalInputExp <= 0)
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkInvalidExpBook }, packet.Id);
            return;
        }

        // Check condition gate on current level -> next level before consuming books.
        long maxNeededExp = CalcCharacterNeedExpToReachableCap(session, state, ch, maxLevel);
        if (maxNeededExp <= 0)
        {
            session.SendResponse(new DlcRelinkUseExpBooksResponse { Code = CodeRelinkConditionError }, packet.Id);
            return;
        }

        // Consume requested books, then compute returned overflow books (largest exp book first).
        var changedItems = new Dictionary<int, int>();
        foreach (var (itemId, count, _) in validBooks)
        {
            int next = state.RelinkItems.GetValueOrDefault(itemId, 0) - count;
            state.RelinkItems[itemId] = next;
            changedItems[itemId] = next;
        }

        int gainedTalentPoints = ApplyCharacterExp(session, state, ch, totalInputExp, maxLevel, out long overflowExp);

        var returnedBooks = new Dictionary<int, int>();
        if (overflowExp > 0)
        {
            // Return overflow using ExpBooks ordered largest-exp-first (deterministic refund).
            var refundCatalog = RelinkItemsTable.Value.Values
                .Where(r => r.Type == ItemTypeExpBook && r.Params is { Count: > 0 } && r.Params[0] > 0)
                .OrderByDescending(r => r.Params[0])
                .ThenBy(r => r.Id)
                .ToList();

            long remaining = overflowExp;
            foreach (var bookCfg in refundCatalog)
            {
                int expVal = bookCfg.Params[0];
                if (remaining < expVal)
                    continue;
                int returnCount = (int)(remaining / expVal);
                if (returnCount <= 0)
                    continue;
                remaining -= (long)returnCount * expVal;

                int before = state.RelinkItems.GetValueOrDefault(bookCfg.Id, 0);
                int maxCount = bookCfg.MaxCount > 0 ? bookCfg.MaxCount : int.MaxValue;
                int next = (int)Math.Min(maxCount, (long)before + returnCount);
                int credited = next - before;
                if (credited > 0)
                {
                    returnedBooks[bookCfg.Id] = credited;
                    state.RelinkItems[bookCfg.Id] = next;
                    changedItems[bookCfg.Id] = next;
                }
            }
        }

        session.player.Save();

        session.SendPush(new NotifyDlcRelinkCharacterData
        {
            Character = new List<DlcRelinkCharacterData> { BuildCharacterDto(ch) }
        });
        session.SendPush(new NotifyDlcRelinkItem
        {
            ChangedItems = changedItems
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkUseExpBooksResponse
        {
            Code = CodeSuccess,
            NewLevel = ch.Level,
            GainedTalentPoint = gainedTalentPoints,
            ReturnedBooks = returnedBooks
        }, packet.Id);
    }

    internal static long CalcCharacterNeedExpToReachableCap(Session session, PlayerDlcRelinkState state, DlcRelinkCharacterRecord ch, int maxLevel)
    {
        int level = ch.Level;
        long totalNeed = 0;
        while (level < maxLevel)
        {
            if (!CharacterLevels.Value.TryGetValue((ch.CharacterId, level), out var row) || row.Exp <= 0)
                break;
            if (row.Condition > 0 && !IsConditionSatisfied(session, state, row.Condition))
                break;
            totalNeed += row.Exp;
            level++;
        }
        return Math.Max(0, totalNeed - ch.Exp);
    }

    internal static int ApplyCharacterExp(
        Session session,
        PlayerDlcRelinkState state,
        DlcRelinkCharacterRecord ch,
        long addedExp,
        int maxLevel,
        out long overflowExp)
    {
        overflowExp = 0;
        if (addedExp <= 0 || ch.Level >= maxLevel)
            return 0;

        long exp = ch.Exp + addedExp;
        int gainedPoints = 0;
        while (ch.Level < maxLevel)
        {
            if (!CharacterLevels.Value.TryGetValue((ch.CharacterId, ch.Level), out var row) || row.Exp <= 0)
                break;
            if (row.Condition > 0 && !IsConditionSatisfied(session, state, row.Condition))
                break;
            if (exp < row.Exp)
                break;

            exp -= row.Exp;
            ch.Level++;
            int addPt = GetCharacterLevelTalentPoint(ch.CharacterId, ch.Level);
            if (addPt > 0)
            {
                ch.TotalTalentPoint += addPt;
                gainedPoints += addPt;
            }
        }

        if (ch.Level >= maxLevel)
        {
            overflowExp = exp;
            ch.Exp = 0;
        }
        else
        {
            ch.Exp = exp;
        }
        return gainedPoints;
    }

    // ---- Talent Tree Handlers ----

    [RequestPacketHandler("DlcRelinkActivateTalentRequest")]
    public static void HandleActivateTalent(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkActivateTalentRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!TryResolveTalentTree(state, req.CharacterId, req.StyleType, out var ch, out var tree, out var treeNodes, out int err))
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = err }, packet.Id);
            return;
        }

        var nodeRow = treeNodes.FirstOrDefault(n => n.TalentId == req.TalentId);
        if (nodeRow is null)
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentNotInTree }, packet.Id);
            return;
        }

        if (nodeRow.PreTalentId > 0)
        {
            if (!tree.Talents.TryGetValue(nodeRow.PreTalentId, out var preRec) || preRec.State != TalentStateActive)
            {
                session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentPreNotActivated }, packet.Id);
                return;
            }
        }

        int maxLevel = TalentMaxLevels.Value.GetValueOrDefault(req.TalentId, 0);
        tree.Talents.TryGetValue(req.TalentId, out var talentRec);
        int currentLevel = talentRec?.Level ?? 0;

        // If suspended, re-activating restores Active at current level (if > 0) or advances if level == 0.
        int targetLevel = (talentRec is not null && talentRec.State == TalentStateSuspended && currentLevel > 0)
            ? currentLevel
            : currentLevel + 1;

        if (maxLevel <= 0 || targetLevel > maxLevel)
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentMaxLevel }, packet.Id);
            return;
        }

        if (!Talents.Value.TryGetValue((req.TalentId, targetLevel), out var talentCfg))
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentNotExist }, packet.Id);
            return;
        }

        if (talentCfg.ExclusiveTalent > 0
            && tree.Talents.TryGetValue(talentCfg.ExclusiveTalent, out var exclRec)
            && exclRec.State == TalentStateActive)
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentExclusive }, packet.Id);
            return;
        }

        if (talentCfg.Condition > 0 && !IsConditionSatisfied(session, state, talentCfg.Condition))
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkConditionError }, packet.Id);
            return;
        }

        bool isReactivatingSuspended = talentRec is not null && talentRec.State == TalentStateSuspended && currentLevel > 0;
        int needPoints = isReactivatingSuspended ? 0 : talentCfg.UsePoint;
        int availablePoints = Math.Max(0, ch.TotalTalentPoint - tree.UsedTalentPoints);
        if (availablePoints < needPoints)
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentPointNotEnough }, packet.Id);
            return;
        }

        bool alreadyPaid = IsTalentLevelCostPaid(talentRec?.PaidCostBitmap, targetLevel);
        int needCoin = (!alreadyPaid && talentCfg.UseCoin > 0) ? talentCfg.UseCoin : 0;
        if (needCoin > 0 && !HasCost(session, state, GameplayCoinItemId, needCoin))
        {
            session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeRelinkTalentCoinNotEnough }, packet.Id);
            return;
        }

        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();
        if (needCoin > 0)
        {
            ConsumeCosts(session, state, new Dictionary<int, int> { [GameplayCoinItemId] = needCoin }, changedRelink, changedInv);
        }

        if (talentRec is null)
        {
            talentRec = new DlcRelinkTalentRecord { TalentId = req.TalentId };
            tree.Talents[req.TalentId] = talentRec;
        }

        talentRec.Level = targetLevel;
        talentRec.State = TalentStateActive;
        talentRec.UsedPoints += needPoints;
        tree.UsedTalentPoints += needPoints;
        if (needCoin > 0 || talentCfg.UseCoin > 0)
            talentRec.PaidCostBitmap = SetTalentLevelCostPaid(talentRec.PaidCostBitmap, targetLevel);

        // Reactivate any suspended child talents whose prereq is now active.
        ReconcileTalentStates(tree, treeNodes);

        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);

        session.SendPush(new NotifyDlcRelinkTalentTreeData
        {
            CharacterId = ch.CharacterId,
            StyleType = req.StyleType,
            TalentTreeData = BuildTalentTreeDto(tree)
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkActivateTalentResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkDeactivateTalentRequest")]
    public static void HandleDeactivateTalent(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkDeactivateTalentRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkDeactivateTalentResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!TryResolveTalentTree(state, req.CharacterId, req.StyleType, out var ch, out var tree, out var treeNodes, out int err))
        {
            session.SendResponse(new DlcRelinkDeactivateTalentResponse { Code = err }, packet.Id);
            return;
        }

        if (!treeNodes.Any(n => n.TalentId == req.TalentId))
        {
            session.SendResponse(new DlcRelinkDeactivateTalentResponse { Code = CodeRelinkTalentNotInTree }, packet.Id);
            return;
        }

        if (!tree.Talents.TryGetValue(req.TalentId, out var talentRec) || talentRec.Level <= 0)
        {
            session.SendResponse(new DlcRelinkDeactivateTalentResponse { Code = CodeRelinkTalentNotActivated }, packet.Id);
            return;
        }

        // Return UsedPoints to pool; preserve PaidCostBitmap so coins/items are not double-charged on reactivation.
        tree.UsedTalentPoints = Math.Max(0, tree.UsedTalentPoints - talentRec.UsedPoints);
        talentRec.Level = 0;
        talentRec.UsedPoints = 0;
        talentRec.State = TalentStateInactive;

        // Suspend any active dependents whose prerequisite is no longer Active (per Lua TalentState.Suspended).
        ReconcileTalentStates(tree, treeNodes);

        session.player.Save();

        session.SendPush(new NotifyDlcRelinkTalentTreeData
        {
            CharacterId = ch.CharacterId,
            StyleType = req.StyleType,
            TalentTreeData = BuildTalentTreeDto(tree)
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkDeactivateTalentResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkOneKeyUpgradeTalentRequest")]
    public static void HandleOneKeyUpgradeTalent(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkOneKeyUpgradeTalentRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkOneKeyUpgradeTalentResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!TryResolveTalentTree(state, req.CharacterId, req.StyleType, out var ch, out var tree, out var treeNodes, out int err))
        {
            session.SendResponse(new DlcRelinkOneKeyUpgradeTalentResponse { Code = err }, packet.Id);
            return;
        }

        int templateId = req.CharacterId * 10 + req.StyleType;
        if (!TalentTemplates.Value.TryGetValue(templateId, out var template)
            || template.TalentIds is null
            || template.TalentLevels is null)
        {
            session.SendResponse(new DlcRelinkOneKeyUpgradeTalentResponse { Code = CodeRelinkTalentTreeNotExist }, packet.Id);
            return;
        }

        int availablePoints = Math.Max(0, ch.TotalTalentPoint - tree.UsedTalentPoints);
        int count = Math.Min(template.TalentIds.Count, template.TalentLevels.Count);
        var changedRelink = new Dictionary<int, int>();
        var changedInv = new List<Item>();

        for (int i = 0; i < count; i++)
        {
            int talentId = template.TalentIds[i];
            int targetMax = template.TalentLevels[i];
            var nodeRow = treeNodes.FirstOrDefault(n => n.TalentId == talentId);
            if (nodeRow is null)
                continue;

            int tableMax = TalentMaxLevels.Value.GetValueOrDefault(talentId, 0);
            int cappedTarget = Math.Min(targetMax, tableMax);

            if (!tree.Talents.TryGetValue(talentId, out var rec))
            {
                rec = new DlcRelinkTalentRecord { TalentId = talentId };
                tree.Talents[talentId] = rec;
            }

            // Skip if prerequisite is not active yet.
            if (nodeRow.PreTalentId > 0
                && (!tree.Talents.TryGetValue(nodeRow.PreTalentId, out var preRec) || preRec.State != TalentStateActive))
            {
                continue;
            }

            if (rec.State == TalentStateSuspended && rec.Level > 0)
                rec.State = TalentStateActive;

            while (rec.Level < cappedTarget)
            {
                int nextLevel = rec.Level + 1;
                if (!Talents.Value.TryGetValue((talentId, nextLevel), out var tCfg))
                    break;
                if (tCfg.ExclusiveTalent > 0
                    && tree.Talents.TryGetValue(tCfg.ExclusiveTalent, out var excl)
                    && excl.State == TalentStateActive)
                    break;
                if (tCfg.Condition > 0 && !IsConditionSatisfied(session, state, tCfg.Condition))
                    break;
                if (availablePoints < tCfg.UsePoint)
                    break;

                bool paid = IsTalentLevelCostPaid(rec.PaidCostBitmap, nextLevel);
                int needCoin = (!paid && tCfg.UseCoin > 0) ? tCfg.UseCoin : 0;
                if (needCoin > 0 && !HasCost(session, state, GameplayCoinItemId, needCoin))
                    break;

                if (needCoin > 0)
                    ConsumeCosts(session, state, new Dictionary<int, int> { [GameplayCoinItemId] = needCoin }, changedRelink, changedInv);

                availablePoints -= tCfg.UsePoint;
                tree.UsedTalentPoints += tCfg.UsePoint;
                rec.UsedPoints += tCfg.UsePoint;
                rec.Level = nextLevel;
                rec.State = TalentStateActive;
                if (needCoin > 0 || tCfg.UseCoin > 0)
                    rec.PaidCostBitmap = SetTalentLevelCostPaid(rec.PaidCostBitmap, nextLevel);
            }
        }

        ReconcileTalentStates(tree, treeNodes);
        session.player.Save();
        FlushItemPushes(session, changedRelink, changedInv);

        session.SendPush(new NotifyDlcRelinkTalentTreeData
        {
            CharacterId = ch.CharacterId,
            StyleType = req.StyleType,
            TalentTreeData = BuildTalentTreeDto(tree)
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkOneKeyUpgradeTalentResponse { Code = CodeSuccess }, packet.Id);
    }

    [RequestPacketHandler("DlcRelinkOneKeyResetTalentRequest")]
    public static void HandleOneKeyResetTalent(Session session, Packet.Request packet)
    {
        var req = packet.Deserialize<DlcRelinkOneKeyResetTalentRequest>();
        if (!EnsureCanModifyBuild(session, out int buildErr))
        {
            session.SendResponse(new DlcRelinkOneKeyResetTalentResponse { Code = buildErr }, packet.Id);
            return;
        }

        var state = EnsureState(session.player, Clock(), out _);
        if (!TryResolveTalentTree(state, req.CharacterId, req.StyleType, out var ch, out var tree, out _, out int err))
        {
            session.SendResponse(new DlcRelinkOneKeyResetTalentResponse { Code = err }, packet.Id);
            return;
        }

        tree.UsedTalentPoints = 0;
        foreach (var (_, rec) in tree.Talents)
        {
            rec.Level = 0;
            rec.UsedPoints = 0;
            rec.State = TalentStateInactive;
            // PaidCostBitmap intentionally preserved.
        }

        session.player.Save();

        session.SendPush(new NotifyDlcRelinkTalentTreeData
        {
            CharacterId = ch.CharacterId,
            StyleType = req.StyleType,
            TalentTreeData = BuildTalentTreeDto(tree)
        });
        SyncRoomPlayerIfInRoom(session, state);

        session.SendResponse(new DlcRelinkOneKeyResetTalentResponse { Code = CodeSuccess }, packet.Id);
    }

    private static bool TryResolveTalentTree(
        PlayerDlcRelinkState state,
        int characterId,
        int styleType,
        out DlcRelinkCharacterRecord ch,
        out DlcRelinkTalentTreeRecord tree,
        out List<DlcRelinkTalentGroupTable> treeNodes,
        out int errorCode)
    {
        ch = null!;
        tree = null!;
        treeNodes = null!;

        if (characterId <= 0 || !state.Characters.TryGetValue(characterId, out var foundCh))
        {
            errorCode = CodeRelinkCharacterDataNotFound;
            return false;
        }

        int configId = characterId * 10 + styleType;
        if (styleType <= 0 || !CharactersByConfigId.Value.TryGetValue(configId, out var styleCfg))
        {
            errorCode = CodeRelinkCharacterNotExistStyleType;
            return false;
        }

        if (!TalentGroupsByTreeId.Value.TryGetValue(styleCfg.TreeId, out var nodes))
        {
            errorCode = CodeRelinkTalentTreeNotExist;
            return false;
        }

        EnsureCharacterTrees(foundCh);
        ch = foundCh;
        tree = foundCh.TalentTrees[styleType];
        treeNodes = nodes;
        errorCode = CodeSuccess;
        return true;
    }

    private static void ReconcileTalentStates(DlcRelinkTalentTreeRecord tree, List<DlcRelinkTalentGroupTable> treeNodes)
    {
        var preMap = treeNodes.ToDictionary(n => n.TalentId, n => n.PreTalentId);
        bool changed;
        do
        {
            changed = false;
            foreach (var (talentId, rec) in tree.Talents)
            {
                if (rec.Level <= 0)
                {
                    if (rec.State != TalentStateInactive)
                    {
                        rec.State = TalentStateInactive;
                        changed = true;
                    }
                    continue;
                }

                bool preOk = !preMap.TryGetValue(talentId, out int preId)
                    || preId <= 0
                    || (tree.Talents.TryGetValue(preId, out var preRec) && preRec.State == TalentStateActive);

                int desiredState = preOk ? TalentStateActive : TalentStateSuspended;
                if (rec.State != desiredState)
                {
                    rec.State = desiredState;
                    changed = true;
                }
            }
        }
        while (changed);
    }

    private static bool IsTalentLevelCostPaid(byte[]? bitmap, int level)
    {
        if (bitmap is null || level <= 0)
            return false;
        int byteIdx = (level - 1) >> 3;
        if (byteIdx >= bitmap.Length)
            return false;
        int bitIdx = (level - 1) & 7;
        return (bitmap[byteIdx] & (1 << bitIdx)) != 0;
    }

    private static byte[] SetTalentLevelCostPaid(byte[]? bitmap, int level)
    {
        if (level <= 0)
            return bitmap ?? Array.Empty<byte>();
        int byteIdx = (level - 1) >> 3;
        int neededLen = byteIdx + 1;
        byte[] result = bitmap is null
            ? new byte[neededLen]
            : (bitmap.Length >= neededLen ? (byte[])bitmap.Clone() : ResizeCopy(bitmap, neededLen));
        int bitIdx = (level - 1) & 7;
        result[byteIdx] |= (byte)(1 << bitIdx);
        return result;
    }

    private static byte[] ResizeCopy(byte[] src, int newLen)
    {
        byte[] dst = new byte[newLen];
        Array.Copy(src, dst, src.Length);
        return dst;
    }
}
