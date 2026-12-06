using System.Reflection;
using AscNet.Common;
using AscNet.Common.Database;
using AscNet.Common.MsgPack;
using AscNet.Common.Util;
using AscNet.GameServer;
using AscNet.GameServer.Handlers;
using AscNet.Table.V2.share.character;
using AscNet.Table.V2.share.character.skill;
using AscNet.Table.V2.share.equip;
using AscNet.Table.V2.share.exhibition;
using AscNet.Table.V2.share.item;
using AscNet.Table.V2.share.trust;
using MessagePack;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace AscNet.Test;

internal partial class Program
{
    private static void ValidateRelogPersistenceCompatibility()
    {
        ValidateEquipUnconfirmedResonanceRelog();
        ValidatePlayerProfileAndKeyPadPersistence();
        ValidateCharacterModulePushesAndExchange();
        ValidateAccountLoginAureoleAndFreeDailyNotify();
    }

    private static void ValidateEquipUnconfirmedResonanceRelog()
    {
        const long playerId = 99_710;
        const int characterId = 1021001;
        HashSet<int> resonatableEquipIds = TableReaderV2.Parse<EquipResonanceTable>()
            .Select(row => row.Id)
            .ToHashSet();
        EquipTable memoryTable = TableReaderV2.Parse<EquipTable>()
            .First(row => row.Site == 1 && row.Star == 6 && resonatableEquipIds.Contains(row.Id));
        EquipResonanceUseItemTable useItemRow = TableReaderV2.Parse<EquipResonanceUseItemTable>()
            .First(row => row.Id == memoryTable.Id && row.ItemId.Count > 0 && row.ItemCount.Count > 0);
        int materialItemId = useItemRow.ItemId[0];
        int materialItemCount = useItemRow.ItemCount[0];

        Player player = CreateDrawCompatibilityPlayer(playerId);
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, [
            new Item { Id = materialItemId, Count = materialItemCount * 5, CreateTime = 1 }
        ]);
        Character roster = CreateDrawCompatibilityCharacter(playerId);
        roster.AddCharacter((uint)characterId, level: 80);
        EquipData equip = roster.AddEquip((uint)memoryTable.Id, level: 45)!;
        equip.Breakthrough = 4;
        equip.CharacterId = characterId;

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(
            out RecordingMongoCollectionProxy<Player> _,
            out RecordingMongoCollectionProxy<Character> characterSpy,
            out RecordingMongoCollectionProxy<Inventory> inventorySpy);
        int packetId = 99_710_000;

        using LoopbackSessionHarness firstHarness = new(roster, player, inventory, "relog-res-1");
        InvokeRegisteredRequestHandler("EquipResonanceRequest", firstHarness.Session, ++packetId,
            new EquipResonanceRequest
            {
                EquipId = (int)equip.Id,
                Slots = [1],
                UseItemId = materialItemId,
                CharacterId = characterId
            });
        EquipResonanceResponse firstRsp = ReadResponsePayload<EquipResonanceResponse>(
            firstHarness, packetId, nameof(EquipResonanceResponse), "first resonance", maxPacketsToRead: 16);
        AssertEqual(0, firstRsp.Code, "first resonance succeeds");
        AssertEqual(1, equip.ResonanceInfo.Count, "first resonance commits directly to active");
        AssertEqual(0, equip.UnconfirmedResonanceInfo.Count, "first resonance leaves no unconfirmed entry");

        // Second resonance on slot 1 produces an unconfirmed roll that MUST be persisted before relog.
        InvokeRegisteredRequestHandler("EquipResonanceRequest", firstHarness.Session, ++packetId,
            new EquipResonanceRequest
            {
                EquipId = (int)equip.Id,
                Slots = [1],
                UseItemId = materialItemId,
                CharacterId = characterId
            });
        EquipResonanceResponse rerollRsp = ReadResponsePayload<EquipResonanceResponse>(
            firstHarness, packetId, nameof(EquipResonanceResponse), "reroll resonance", maxPacketsToRead: 16);
        AssertEqual(0, rerollRsp.Code, "reroll resonance succeeds");
        AssertEqual(1, rerollRsp.ResonanceDatas.Count, "reroll returns 1 resonance");
        AssertEqual(1, equip.UnconfirmedResonanceInfo.Count, "reroll persisted on equip.UnconfirmedResonanceInfo");
        AssertEqual(rerollRsp.ResonanceDatas[0].TemplateId, equip.UnconfirmedResonanceInfo[0].TemplateId,
            "unconfirmed template matches response");
        AssertEqual(true, characterSpy.LastReplacement is not null, "reroll saved character to MongoDB");
        AssertEqual(true, inventorySpy.LastReplacement is not null, "reroll saved inventory to MongoDB");

        // Simulate relog from the last saved character document + NormalizeEquipResonances + fresh session.
        Character reloadedRoster = BsonSerializer.Deserialize<Character>(characterSpy.LastReplacement!.ToBson());
        EquipData reloadedEquip = reloadedRoster.Equips.Single(candidate => candidate.Id == equip.Id);
        _ = Character.NormalizeEquipResonances(reloadedEquip);
        AssertEqual(1, reloadedEquip.UnconfirmedResonanceInfo.Count,
            "unconfirmed reroll survives saved BSON reload and NormalizeEquipResonances");
        AssertEqual(rerollRsp.ResonanceDatas[0].TemplateId, reloadedEquip.UnconfirmedResonanceInfo[0].TemplateId,
            "reloaded unconfirmed template preserved");

        using LoopbackSessionHarness relogHarness = new(reloadedRoster, player, inventory, "relog-res-2");
        AssertEqual(0, relogHarness.Session.PendingEquipResonances.Count, "fresh session has empty in-memory pending map");

        InvokeRegisteredRequestHandler("EquipResonanceConfirmRequest", relogHarness.Session, ++packetId,
            new EquipResonanceConfirmRequest { EquipId = (int)equip.Id, Slot = 1, IsUse = true });
        EquipResonanceConfirmResponse confirmRsp = ReadResponsePayload<EquipResonanceConfirmResponse>(
            relogHarness, packetId, nameof(EquipResonanceConfirmResponse), "confirm after relog", maxPacketsToRead: 16);
        AssertEqual(0, confirmRsp.Code, "confirm after relog succeeds from persisted UnconfirmedResonanceInfo");
        AssertEqual(rerollRsp.ResonanceDatas[0].TemplateId, reloadedEquip.ResonanceInfo.Single(r => r.Slot == 1).TemplateId,
            "confirmed resonance replaces active slot");
        AssertEqual(0, reloadedEquip.UnconfirmedResonanceInfo.Count, "confirm clears UnconfirmedResonanceInfo");

        // Failure boundary: confirming again without an unconfirmed roll fails with 20021038.
        InvokeRegisteredRequestHandler("EquipResonanceConfirmRequest", relogHarness.Session, ++packetId,
            new EquipResonanceConfirmRequest { EquipId = (int)equip.Id, Slot = 1, IsUse = true });
        EquipResonanceConfirmResponse repeatConfirm = ReadResponsePayload<EquipResonanceConfirmResponse>(
            relogHarness, packetId, nameof(EquipResonanceConfirmResponse), "repeat confirm", maxPacketsToRead: 16);
        AssertEqual(20021038, repeatConfirm.Code, "confirm without pending roll rejected");

        // Discard flow after relog (IsUse = false) clears UnconfirmedResonanceInfo and persists the cleared state.
        int activeTemplateBeforeDiscard = reloadedEquip.ResonanceInfo.Single(r => r.Slot == 1).TemplateId;
        InvokeRegisteredRequestHandler("EquipResonanceRequest", relogHarness.Session, ++packetId,
            new EquipResonanceRequest
            {
                EquipId = (int)equip.Id,
                Slots = [1],
                UseItemId = materialItemId,
                CharacterId = characterId
            });
        AssertEqual(0, ReadResponsePayload<EquipResonanceResponse>(
            relogHarness, packetId, nameof(EquipResonanceResponse), "second reroll", maxPacketsToRead: 16).Code,
            "second reroll succeeds");

        Character reloadedForDiscard = BsonSerializer.Deserialize<Character>(characterSpy.LastReplacement!.ToBson());
        EquipData discardEquip = reloadedForDiscard.Equips.Single(candidate => candidate.Id == equip.Id);
        _ = Character.NormalizeEquipResonances(discardEquip);
        AssertEqual(1, discardEquip.UnconfirmedResonanceInfo.Count, "second reroll survives relog");

        using LoopbackSessionHarness discardHarness = new(reloadedForDiscard, player, inventory, "relog-res-3");
        InvokeRegisteredRequestHandler("EquipResonanceConfirmRequest", discardHarness.Session, ++packetId,
            new EquipResonanceConfirmRequest { EquipId = (int)equip.Id, Slot = 1, IsUse = false });
        AssertEqual(0, ReadResponsePayload<EquipResonanceConfirmResponse>(
            discardHarness, packetId, nameof(EquipResonanceConfirmResponse), "discard after relog", maxPacketsToRead: 16).Code,
            "discard after relog succeeds");
        AssertEqual(activeTemplateBeforeDiscard, discardEquip.ResonanceInfo.Single(r => r.Slot == 1).TemplateId,
            "discard preserves active resonance");
        AssertEqual(0, discardEquip.UnconfirmedResonanceInfo.Count, "discard clears UnconfirmedResonanceInfo");
        Character afterDiscardReload = BsonSerializer.Deserialize<Character>(characterSpy.LastReplacement!.ToBson());
        AssertEqual(0, afterDiscardReload.Equips.Single(c => c.Id == equip.Id).UnconfirmedResonanceInfo.Count,
            "discard cleared UnconfirmedResonanceInfo in persisted character");
    }

    private static void ValidatePlayerProfileAndKeyPadPersistence()
    {
        const long playerId = 99_711;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
        Character roster = CreateDrawCompatibilityCharacter(playerId);

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(
            out RecordingMongoCollectionProxy<Player> playerSpy,
            out _,
            out _,
            out _);
        using LoopbackSessionHarness harness = new(roster, player, inventory, "relog-player");
        int packetId = 99_711_000;

        // Fresh player has null KeyPadSetting in NotifyLogin (triggers client TryFirstSync).
        NotifyLogin freshLogin = InvokeBuildNotifyLogin(harness.Session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        AssertEqual(true, freshLogin.KeyPadSetting is null, "fresh player NotifyLogin.KeyPadSetting is null");

        // ChangePlayerSignRequest saves to MongoDB.
        InvokeRegisteredRequestHandler("ChangePlayerSignRequest", harness.Session, ++packetId,
            new ChangePlayerSignRequest { Msg = "Gray Raven Commandant" });
        AssertEqual(0, ReadResponsePayload<ChangePlayerSignResponse>(
            harness, packetId, nameof(ChangePlayerSignResponse), "sign", maxPacketsToRead: 8).Code, "sign succeeds");
        AssertEqual(true, playerSpy.LastReplacement is not null, "ChangePlayerSignRequest calls Save()");
        AssertEqual("Gray Raven Commandant",
            BsonSerializer.Deserialize<Player>(playerSpy.LastReplacement!.ToBson()).PlayerData.Sign,
            "saved sign survives BSON reload");

        // ChangePlayerBirthdayRequest saves clean Birthday to MongoDB.
        InvokeRegisteredRequestHandler("ChangePlayerBirthdayRequest", harness.Session, ++packetId,
            new ChangePlayerBirthdayRequest { Mon = 9, Day = 21 });
        AssertEqual(0, ReadResponsePayload<ChangePlayerBirthdayResponse>(
            harness, packetId, nameof(ChangePlayerBirthdayResponse), "birthday", maxPacketsToRead: 8).Code, "birthday succeeds");
        Player reloadedAfterBirthday = BsonSerializer.Deserialize<Player>(playerSpy.LastReplacement!.ToBson());
        AssertEqual(9L, reloadedAfterBirthday.PlayerData.Birthday!.Mon, "saved birthday month survives BSON reload");
        AssertEqual(21L, reloadedAfterBirthday.PlayerData.Birthday!.Day, "saved birthday day survives BSON reload");

        // SyncPlayerKeyPadSettingRequest persists full scheme list + UiData map.
        InvokeRegisteredRequestHandler("SyncPlayerKeyPadSettingRequest", harness.Session, ++packetId,
            new SyncPlayerKeyPadSettingRequest
            {
                CurSchemeId = 1,
                PlayerKeyPadSettingList =
                [
                    new XKeyPadPanelCustomData
                    {
                        SchemeId = 1,
                        Version = 2,
                        BallDirection = 1,
                        IsShowFps = true,
                        IsShowSignal = true,
                        IsShowQteIcon = false,
                        JoystickType = 1,
                        SafeScreenAreaWidth = 0.95f,
                        SafeScreenAreaHeight = 0.9f,
                        UiData = new Dictionary<int, XCustomComponentData>
                        {
                            [10] = new XCustomComponentData { PositionX = 12.5f, PositionY = -4.0f, Scale = 1.1f, Alpha = 0.8f, IsActive = true, IsShowPcTips = false }
                        }
                    }
                ]
            });
        AssertEqual(0, ReadResponsePayload<SyncPlayerKeyPadSettingResponse>(
            harness, packetId, nameof(SyncPlayerKeyPadSettingResponse), "keypad sync", maxPacketsToRead: 8).Code, "keypad sync succeeds");

        // RecordPlayerKeyPadSettingRequest upserts second scheme (with null UiData from empty Lua table).
        InvokeRegisteredRequestHandler("RecordPlayerKeyPadSettingRequest", harness.Session, ++packetId,
            new RecordPlayerKeyPadSettingRequest
            {
                CurSchemeId = 2,
                KeyPadCustomData = new XKeyPadPanelCustomData
                {
                    SchemeId = 2,
                    Version = 3,
                    BallDirection = 2,
                    IsShowFps = false,
                    UiData = null
                }
            });
        AssertEqual(0, ReadResponsePayload<RecordPlayerKeyPadSettingResponse>(
            harness, packetId, nameof(RecordPlayerKeyPadSettingResponse), "keypad record scheme 2", maxPacketsToRead: 8).Code,
            "keypad record scheme 2 succeeds");

        // RecordPlayerKeyPadSettingRequest with default scheme (CurSchemeId = 0, KeyPadCustomData = null) preserves custom schemes.
        InvokeRegisteredRequestHandler("RecordPlayerKeyPadSettingRequest", harness.Session, ++packetId,
            new RecordPlayerKeyPadSettingRequest { CurSchemeId = 0, KeyPadCustomData = null });
        AssertEqual(0, ReadResponsePayload<RecordPlayerKeyPadSettingResponse>(
            harness, packetId, nameof(RecordPlayerKeyPadSettingResponse), "keypad record default", maxPacketsToRead: 8).Code,
            "keypad record default succeeds");

        // BSON reload from last saved MongoDB document + NotifyLogin.KeyPadSetting roundtrip.
        Player reloadedKeyPadPlayer = BsonSerializer.Deserialize<Player>(playerSpy.LastReplacement!.ToBson());
        harness.Session.player = reloadedKeyPadPlayer;
        NotifyLogin relogLogin = InvokeBuildNotifyLogin(harness.Session, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        AssertEqual(true, relogLogin.KeyPadSetting is not null, "relog NotifyLogin.KeyPadSetting is populated");
        AssertEqual(0, relogLogin.KeyPadSetting!.CurSchemeId, "relog KeyPadSetting preserves CurSchemeId");
        AssertEqual(2, relogLogin.KeyPadSetting.PlayerKeyPadSettingList.Count, "relog KeyPadSetting preserves both custom schemes");
        AssertEqual(12.5f, relogLogin.KeyPadSetting.PlayerKeyPadSettingList.Single(p => p.SchemeId == 1).UiData[10].PositionX,
            "relog KeyPadSetting preserves UiData component fields");
        AssertEqual(0, relogLogin.KeyPadSetting.PlayerKeyPadSettingList.Single(p => p.SchemeId == 2).UiData.Count,
            "relog KeyPadSetting handles null UiData as empty dictionary");

        // Verify MessagePack wire serialization for PC vs Android.
        byte[] pcBytes = AndroidNotifyLoginSerializer.Serialize(relogLogin, isAndroid: false);
        NotifyLogin decodedPc = MessagePackSerializer.Deserialize<NotifyLogin>(pcBytes);
        AssertEqual(2, decodedPc.KeyPadSetting?.PlayerKeyPadSettingList.Count ?? -1,
            "PC NotifyLogin wire payload carries KeyPadSetting");
        byte[] androidBytes = AndroidNotifyLoginSerializer.Serialize(relogLogin, isAndroid: true);
        _ = ReadNotifyLoginKeys(androidBytes, out _, out bool androidKeyPadIsNil);
        AssertEqual(true, androidKeyPadIsNil, "Android NotifyLogin serializer still keeps KeyPadSetting nil");
    }

    private static void ValidateCharacterModulePushesAndExchange()
    {
        const long playerId = 99_712;
        Player player = CreateDrawCompatibilityPlayer(playerId);
        player.PlayerData.Level = 80;

        Dictionary<int, List<int>> multiSkillGroups = TableReaderV2.Parse<CharacterSkillGroupTable>()
            .Where(row => row.SkillId.Count >= 2)
            .ToDictionary(row => row.Id, row => row.SkillId.Where(id => id > 0).Distinct().ToList());
        var switchableEntry = TableReaderV2.Parse<CharacterSkillTable>()
            .Where(row => Character.IsOwnableCharacter((uint)row.CharacterId))
            .SelectMany(row => row.SkillGroupId
                .Where(groupId => multiSkillGroups.TryGetValue(groupId, out List<int>? ids) && ids.Count >= 2)
                .Select(groupId => (row.CharacterId, SkillIds: multiSkillGroups[groupId])))
            .First(candidate =>
            {
                Character probe = CreateDrawCompatibilityCharacter(playerId);
                probe.AddCharacter((uint)candidate.CharacterId, level: 1);
                CharacterData probeChar = probe.Characters.Single();
                return probeChar.SkillList.Any(skill => candidate.SkillIds.Contains((int)skill.Id));
            });

        CharacterTable exchangeChar = TableReaderV2.Parse<CharacterTable>()
            .First(row => row.Id != switchableEntry.CharacterId
                && row.ItemId > 0
                && Character.IsOwnableCharacter((uint)row.Id));
        int composeCount = Character.GetMinCharacterFragment(exchangeChar.Id)?.ComposeCount ?? 50;

        CharacterTable switchableTable = TableReaderV2.Parse<CharacterTable>().First(row => row.Id == switchableEntry.CharacterId);
        ItemTable expItem = TableReaderV2.Parse<ItemTable>()
            .First(row => row.GetCharacterExp(switchableTable.Type) > 0);
        CharacterTrustItemTable giftItem = TableReaderV2.Parse<CharacterTrustItemTable>().First();

        Character roster = CreateDrawCompatibilityCharacter(playerId);
        roster.AddCharacter((uint)switchableEntry.CharacterId, level: 1);
        int ownedComposeCount = Character.GetMinCharacterFragment(switchableTable.Id)?.ComposeCount ?? 50;

        Inventory inventory = CreateDrawCompatibilityInventory(playerId, [
            new Item { Id = expItem.Id, Count = 5, CreateTime = 1 },
            new Item { Id = giftItem.Id, Count = 5, CreateTime = 1 },
            new Item { Id = switchableTable.ItemId, Count = ownedComposeCount + 10, CreateTime = 1 },
            new Item { Id = exchangeChar.ItemId, Count = composeCount + 7, CreateTime = 1 }
        ]);

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForDailySignInCompatibility(out _, out _, out _);
        using LoopbackSessionHarness harness = new(roster, player, inventory, "relog-char");
        int packetId = 99_712_000;

        // 1. CharacterSwitchSkillRequest pushes NotifyCharacterDataList before response.
        CharacterData switchChar = roster.Characters.Single(c => c.Id == (uint)switchableEntry.CharacterId);
        uint currentSkillId = switchChar.SkillList.First(s => switchableEntry.SkillIds.Contains((int)s.Id)).Id;
        int targetSkillId = switchableEntry.SkillIds.First(id => id != (int)currentSkillId);

        InvokeRegisteredRequestHandler("CharacterSwitchSkillRequest", harness.Session, ++packetId,
            new CharacterSwitchSkillRequest { SkillId = targetSkillId });
        List<Packet> switchPackets = ReadPacketsUntilResponse(harness, packetId, nameof(CharacterSwitchSkillResponse));
        AssertEqual(true, HasPush(switchPackets, nameof(NotifyCharacterDataList)),
            "CharacterSwitchSkillRequest pushes NotifyCharacterDataList");
        AssertEqual(0, ReadResponsePayload<CharacterSwitchSkillResponse>(
            switchPackets.Last(), nameof(CharacterSwitchSkillResponse)).Code,
            "CharacterSwitchSkillRequest succeeds");

        // 2. CharacterLevelUpRequest succeeds and pushes NotifyCharacterDataList + syncs tasks.
        InvokeRegisteredRequestHandler("CharacterLevelUpRequest", harness.Session, ++packetId,
            new CharacterLevelUpRequest
            {
                TemplateId = (uint)switchableEntry.CharacterId,
                UseItems = new Dictionary<int, int> { [expItem.Id] = 1 }
            });
        List<Packet> levelUpPackets = ReadPacketsUntilResponse(harness, packetId, nameof(CharacterLevelUpResponse));
        AssertEqual(0, ReadResponsePayload<CharacterLevelUpResponse>(
            levelUpPackets.Last(), nameof(CharacterLevelUpResponse)).Code,
            "CharacterLevelUpRequest succeeds");
        AssertEqual(true, HasPush(levelUpPackets, nameof(NotifyCharacterDataList)),
            "CharacterLevelUpRequest pushes NotifyCharacterDataList");

        // 3. CharacterSendGiftRequest succeeds and pushes NotifyCharacterTrustInfo + syncs tasks.
        InvokeRegisteredRequestHandler("CharacterSendGiftRequest", harness.Session, ++packetId,
            new CharacterSendGiftRequest
            {
                TemplateId = switchableEntry.CharacterId,
                GiftItems = new Dictionary<int, int> { [giftItem.Id] = 1 }
            });
        List<Packet> giftPackets = ReadPacketsUntilResponse(harness, packetId, nameof(CharacterSendGiftResponse));
        AssertEqual(0, ReadResponsePayload<CharacterSendGiftResponse>(
            giftPackets.Last(), nameof(CharacterSendGiftResponse)).Code,
            "CharacterSendGiftRequest succeeds");
        AssertEqual(true, HasPush(giftPackets, nameof(NotifyCharacterTrustInfo)),
            "CharacterSendGiftRequest pushes NotifyCharacterTrustInfo");

        // 4. CharacterExchangeRequest rejects already-owned character BEFORE debiting shards or pushing NotifyItemDataList.
        long shardsBeforeDuplicate = inventory.Items.Single(i => i.Id == switchableTable.ItemId).Count;
        InvokeRegisteredRequestHandler("CharacterExchangeRequest", harness.Session, ++packetId,
            new CharacterExchangeRequest { TemplateId = switchableTable.Id });
        List<Packet> dupExchangePackets = ReadPacketsUntilResponse(harness, packetId, nameof(CharacterExchangeResponse));
        AssertEqual(20009022, ReadResponsePayload<CharacterExchangeResponse>(
            dupExchangePackets.Last(), nameof(CharacterExchangeResponse)).Code,
            "duplicate CharacterExchangeRequest rejected with 20009022");
        AssertEqual(shardsBeforeDuplicate, inventory.Items.Single(i => i.Id == switchableTable.ItemId).Count,
            "duplicate CharacterExchangeRequest does not debit shards");
        AssertEqual(false, HasPush(dupExchangePackets, nameof(NotifyItemDataList)),
            "duplicate CharacterExchangeRequest sends no NotifyItemDataList push");

        // 5. CharacterExchangeRequest succeeds for unowned character, debits shards, and persists character.
        InvokeRegisteredRequestHandler("CharacterExchangeRequest", harness.Session, ++packetId,
            new CharacterExchangeRequest { TemplateId = exchangeChar.Id });
        List<Packet> exchangePackets = ReadPacketsUntilResponse(harness, packetId, nameof(CharacterExchangeResponse));
        AssertEqual(0, ReadResponsePayload<CharacterExchangeResponse>(
            exchangePackets.Last(), nameof(CharacterExchangeResponse)).Code,
            "valid CharacterExchangeRequest succeeds");
        AssertEqual(7L, inventory.Items.Single(i => i.Id == exchangeChar.ItemId).Count,
            "valid CharacterExchangeRequest debits exact composeCount shards");
        AssertEqual(true, HasPush(exchangePackets, nameof(NotifyItemDataList)),
            "valid CharacterExchangeRequest pushes NotifyItemDataList");
        AssertEqual(true, HasPush(exchangePackets, nameof(NotifyCharacterDataList)),
            "valid CharacterExchangeRequest pushes NotifyCharacterDataList");
        AssertEqual(true, BsonSerializer.Deserialize<Character>(roster.ToBson()).Characters.Any(c => c.Id == (uint)exchangeChar.Id),
            "exchanged character survives BSON reload");
    }

    private static void ValidateAccountLoginAureoleAndFreeDailyNotify()
    {
        const long playerId = 99_713;
        List<ExhibitionLimitTable> limits = TableReaderV2.Parse<ExhibitionLimitTable>()
            .Where(row => row.AureoleIds.Count > 0).Take(2).ToList();
        AssertEqual(2, limits.Count, "two ExhibitionLimit rows with aureoles");

        Player player = CreateDrawCompatibilityPlayer(playerId);
        Inventory inventory = CreateDrawCompatibilityInventory(playerId, []);
        Character roster = CreateDrawCompatibilityCharacter(playerId);
        roster.Characters =
        [
            new CharacterData { Id = (uint)limits[0].CharacterId, Level = 80, LiberateLv = 5, LiberateAureoleId = limits[0].AureoleIds[0] },
            new CharacterData { Id = (uint)limits[1].CharacterId, Level = 80, LiberateLv = 5, LiberateAureoleId = 0 }
        ];

        using MongoCollectionOverride mongo = MongoCollectionOverride.InstallForBiancaCompatibility(out _, out _, out _, out _);
        using LoopbackSessionHarness harness = new(roster, player, inventory, "relog-account");

        // 1. ToLoginCharacter copies LiberateAureoleId on NotifyLogin.
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        NotifyLogin login = InvokeBuildNotifyLogin(harness.Session, now);
        AssertEqual(limits[0].AureoleIds[0],
            login.CharacterList.Single(c => c.Id == limits[0].CharacterId).LiberateAureoleId,
            "NotifyLogin.CharacterList copies non-zero LiberateAureoleId");
        AssertEqual(0,
            login.CharacterList.Single(c => c.Id == limits[1].CharacterId).LiberateAureoleId,
            "NotifyLogin.CharacterList keeps zero LiberateAureoleId for unset character");

        // 2. BuildPurchaseDailyNotify checks persisted claim state for free packs 90943 (daily) and 90944 (weekly).
        PurchaseDailyNotify freshNotify = InvokeBuildPurchaseDailyNotify(player, now);
        AssertEqual(true, freshNotify.FreeRewardInfoList.Any(item => item.Id == 90943),
            "unclaimed daily pack 90943 appears in FreeRewardInfoList");
        AssertEqual(true, freshNotify.FreeRewardInfoList.Any(item => item.Id == 90944),
            "unclaimed weekly pack 90944 appears in FreeRewardInfoList");

        // Claim 90943 today -> omitted on relog today, still shows 90944.
        player.PurchaseBuyTimes[90943] = 1;
        player.PurchasePeriodBuyTimes[90943] = 1;
        player.PurchaseLastBuyTimes[90943] = now;
        PurchaseDailyNotify afterDailyClaim = InvokeBuildPurchaseDailyNotify(player, now);
        AssertEqual(false, afterDailyClaim.FreeRewardInfoList.Any(item => item.Id == 90943),
            "claimed daily pack 90943 omitted from FreeRewardInfoList on relog");
        AssertEqual(true, afterDailyClaim.FreeRewardInfoList.Any(item => item.Id == 90944),
            "unclaimed weekly pack 90944 remains in FreeRewardInfoList");

        // Next day -> 90943 resets and reappears.
        PurchaseDailyNotify nextDayNotify = InvokeBuildPurchaseDailyNotify(player, now + 86_400);
        AssertEqual(true, nextDayNotify.FreeRewardInfoList.Any(item => item.Id == 90943),
            "daily pack 90943 reappears after daily reset");

        // Claim 90944 this week -> omitted this week, reappears after weekly reset (+7 days).
        player.PurchaseBuyTimes[90944] = 1;
        player.PurchasePeriodBuyTimes[90944] = 1;
        player.PurchaseLastBuyTimes[90944] = now;
        PurchaseDailyNotify afterWeeklyClaim = InvokeBuildPurchaseDailyNotify(player, now);
        AssertEqual(false, afterWeeklyClaim.FreeRewardInfoList.Any(item => item.Id == 90944),
            "claimed weekly pack 90944 omitted from FreeRewardInfoList on relog");
        PurchaseDailyNotify nextWeekNotify = InvokeBuildPurchaseDailyNotify(player, now + (7 * 86_400));
        AssertEqual(true, nextWeekNotify.FreeRewardInfoList.Any(item => item.Id == 90944),
            "weekly pack 90944 reappears after weekly reset");
    }

    private static bool HasPush(List<Packet> packets, string pushName) =>
        packets.Any(packet => packet.Type == Packet.ContentType.Push
            && MessagePackSerializer.Deserialize<Packet.Push>(packet.Content).Name == pushName);

    private static List<Packet> ReadPacketsUntilResponse(LoopbackSessionHarness harness, int requestId, string responseName)
    {
        List<Packet> packets = [];
        for (int i = 0; i < 16; i++)
        {
            Packet packet = harness.ReadPacket(responseName);
            packets.Add(packet);
            if (packet.Type == Packet.ContentType.Response
                && MessagePackSerializer.Deserialize<Packet.Response>(packet.Content).Id == requestId)
                return packets;
        }
        throw new InvalidDataException($"Did not receive {responseName} for request {requestId}.");
    }

    private static NotifyLogin InvokeBuildNotifyLogin(Session session, long now)
    {
        MethodInfo method = typeof(AccountModule).GetMethod(
            "BuildNotifyLogin",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(Session), typeof(long)],
            modifiers: null) ?? throw new InvalidOperationException("AccountModule.BuildNotifyLogin(Session, long) not found.");
        return (NotifyLogin)method.Invoke(null, [session, now])!;
    }

    private static PurchaseDailyNotify InvokeBuildPurchaseDailyNotify(Player player, long now)
    {
        MethodInfo method = typeof(AccountModule).GetMethod(
            "BuildPurchaseDailyNotify",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(Player), typeof(long)],
            modifiers: null) ?? throw new InvalidOperationException("AccountModule.BuildPurchaseDailyNotify(Player, long) not found.");
        return (PurchaseDailyNotify)method.Invoke(null, [player, now])!;
    }
}
