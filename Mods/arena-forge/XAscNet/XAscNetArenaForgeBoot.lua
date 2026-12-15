-- Arena Forge boot: required by core's XAscNetModList at game start (every installed XAscNet/*Boot module is).
-- Integrates Arena Forge into Battle -> Challenge -> Regular Challenge, registers the main screen's second-menu entry,
-- and binds the Ctrl+Shift+F hotkey; the UI loads on first use. Never throws.
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local I18n = require("XAscNet/XAscNetI18n")
local U = CS.UnityEngine
local Boot = {}
local TEXT = {
    name = {en = "Arena Forge", ja = "アリーナフォージ", ko = "아레나 포지", ["zh-CN"] = "竞技场工坊", ["zh-TW"] = "競技場工坊"},
    tip_default = {en = "Custom Boss Rush", ja = "カスタムボスラッシュ", ko = "커스텀 보스 러시", ["zh-CN"] = "自定义 Boss 连战", ["zh-TW"] = "自訂 Boss 連戰"},
    tip_armed = {
        en = "Armed: %dW / %d Enemies",
        ja = "編成済: %dW / %d 体",
        ko = "편성됨: %dW / %d 적",
        ["zh-CN"] = "已就绪：%d波 / %d敌",
        ["zh-TW"] = "已就緒：%d波 / %d敵",
    },
    armed = {en = "Armed", ja = "編成済", ko = "편성됨", ["zh-CN"] = "已就绪", ["zh-TW"] = "已就緒"},
    always_open = {en = "Always Open", ja = "常時開放", ko = "상시 개방", ["zh-CN"] = "常驻开放", ["zh-TW"] = "常駐開放"},
    clear = {en = "CLEAR", ja = "クリア", ko = "클리어", ["zh-CN"] = "通关", ["zh-TW"] = "通關"},
    clear_time = {en = "CLEAR TIME", ja = "クリアタイム", ko = "클리어 타임", ["zh-CN"] = "通关时间", ["zh-TW"] = "通關時間"},
    settle_title = {en = "%s  •  %s", ja = "%s  •  %s", ko = "%s  •  %s", ["zh-CN"] = "%s  •  %s", ["zh-TW"] = "%s  •  %s"},
    rush_title = {en = "Custom Boss Rush  •  %d Wave(s), %d Boss(es)", ja = "カスタムボスラッシュ  •  %dウェーブ・ボス%d体", ko = "커스텀 보스 러시  •  %d웨이브, 보스 %d기", ["zh-CN"] = "自定义 Boss 连战  •  %d 波、%d 个 Boss", ["zh-TW"] = "自訂 Boss 連戰  •  %d 波、%d 個 Boss"},
    clear_tip = {en = "Arena Forge Clear", ja = "アリーナフォージ クリア", ko = "아레나 포지 클리어", ["zh-CN"] = "竞技场工坊通关", ["zh-TW"] = "競技場工坊通關"},
}
local function tr(key, ...)
    return I18n.Translator(TEXT)(key, ...)
end

local ARENA_FORGE_ID = 990004
local REGULAR_CHALLENGE_ANCHOR_CHAPTER_TYPE = 10 -- War Zone (tag 8: Regular Challenge)
local FALLBACK_ICON = "Assets/Product/Texture/Atlas/UiMain/UiMainIconLogoCartoon.png"

-- Hot reload re-runs this chunk: keep one hotkey GameObject and one GetManagers wrapper; replace callbacks in place.
local state = rawget(_G, "XAscNetArenaForgeBootState")
if not state then
    state = {}
    rawset(_G, "XAscNetArenaForgeBootState", state)
end

local function forge() return require("XAscNet/XAscNetArenaForge") end

local function getArmedInfo()
    local forgeState = rawget(_G, "XAscNetArenaForgeState")
    local armed = forgeState and forgeState.armed
    if armed and armed.active then
        return armed
    end
    return nil
end

local function tryIconFromChapterType(origGetManagers, chapterType)
    if not (origGetManagers and chapterType) then return nil end
    local ok, list = pcall(origGetManagers, chapterType)
    if not (ok and type(list) == "table") then return nil end
    for _, mgr in ipairs(list) do
        if type(mgr) == "table" then
            if type(mgr.ExGetIcon) == "function" then
                local iok, icon = pcall(mgr.ExGetIcon, mgr)
                if iok and type(icon) == "string" and icon ~= "" then
                    return icon
                end
            end
            if type(mgr.ExGetConfig) == "function" then
                local cok, cfg = pcall(mgr.ExGetConfig, mgr)
                if cok and type(cfg) == "table" and type(cfg.Icon) == "string" and cfg.Icon ~= "" then
                    return cfg.Icon
                end
            end
        end
    end
    return nil
end

local function resolveBannerIcon()
    if type(state.cachedIcon) == "string" and state.cachedIcon ~= "" then
        return state.cachedIcon
    end
    local enumConst = rawget(_G, "XEnumConst")
    local chapterTypes = enumConst and enumConst.FuBen and enumConst.FuBen.ChapterType
    local orig = state.origGetManagers
    if orig then
        local candidates = {
            chapterTypes and chapterTypes.Reform or nil,
            5, -- Phantom Pain Cage
            REGULAR_CHALLENGE_ANCHOR_CHAPTER_TYPE, -- War Zone
        }
        for i = 1, 3 do
            local ct = candidates[i]
            if ct then
                local icon = tryIconFromChapterType(orig, ct)
                if icon then
                    state.cachedIcon = icon
                    return icon
                end
            end
        end
    end
    return FALLBACK_ICON
end

local function buildChallengeManager()
    local mgr = state.challengeManager or {}
    state.challengeManager = mgr

    function mgr:ExGetConfig()
        return {
            Priority = 5,
            Id = ARENA_FORGE_ID,
            Name = tr("name"),
            Icon = resolveBannerIcon(),
        }
    end

    function mgr:ExGetId()
        return ARENA_FORGE_ID
    end

    function mgr:ExGetChapterType()
        return ARENA_FORGE_ID
    end

    function mgr:ExGetName()
        return tr("name")
    end

    function mgr:ExGetIcon()
        return resolveBannerIcon()
    end

    function mgr:ExGetProgressTip()
        local armed = getArmedInfo()
        if armed then
            return tr("tip_armed", armed.waves or 1, armed.enemies or 1)
        end
        return tr("tip_default")
    end

    function mgr:ExGetRunningTimeStr()
        if getArmedInfo() then
            return tr("armed")
        end
        return tr("always_open")
    end

    function mgr:ExGetOpenTimeStr()
        return self:ExGetRunningTimeStr()
    end

    function mgr:ExGetRewardId()
        return 0
    end

    function mgr:ExGetIsLocked()
        return false
    end

    function mgr:ExGetLockTip()
        return ""
    end

    function mgr:ExCheckIsShowRedPoint()
        return false
    end

    function mgr:ExCheckInTime()
        return true
    end

    function mgr:ExCheckIsFinished()
        return false
    end

    function mgr:ExCheckIsClear()
        return false
    end

    function mgr:ExOpenMainUi()
        local ok, err = xpcall(function() forge().Open() end, debug.traceback)
        if not ok then
            local log = rawget(_G, "XLog")
            if log then log.Error("Arena Forge Regular Challenge open failed: " .. tostring(err)) end
        end
    end

    return mgr
end

local function installChallengeCard()
    local data = rawget(_G, "XDataCenter")
    local fubenEx = data and data.FubenManagerEx
    if not (fubenEx and type(fubenEx.GetManagers) == "function") then
        return false
    end

    local mgr = buildChallengeManager()

    state.getManagersHook = function(...)
        local orig = state.origGetManagers
        local result = orig(...)
        local arg1, arg2 = ...
        local chapterType = (arg1 == fubenEx) and arg2 or arg1
        if chapterType == REGULAR_CHALLENGE_ANCHOR_CHAPTER_TYPE and type(result) == "table" then
            local copy = {}
            local alreadyPresent = false
            for i = 1, #result do
                local item = result[i]
                copy[i] = item
                if item == mgr then
                    alreadyPresent = true
                elseif type(item) == "table" and type(item.ExGetConfig) == "function" then
                    local ok, cfg = pcall(item.ExGetConfig, item)
                    if ok and type(cfg) == "table" and cfg.Id == ARENA_FORGE_ID then
                        alreadyPresent = true
                    end
                end
            end
            if not alreadyPresent then
                copy[#copy + 1] = mgr
            end
            return copy
        end
        return result
    end

    if fubenEx.GetManagers ~= state.wrappedGetManagers then
        state.origGetManagers = fubenEx.GetManagers
        state.cachedIcon = nil
        state.wrappedGetManagers = function(...)
            return state.getManagersHook(...)
        end
        fubenEx.GetManagers = state.wrappedGetManagers
    end
    state.fubenWrapped = true
    return true
end

-- AI Desync for multi-boss / duplicate spawns: PGR spawns wave enemies on the same frame under one
-- deterministic fight seed, causing duplicate bosses to move in lockstep. Staggering each duplicate's
-- movement & turn speeds via CS.XFightDelegate.GetNpcBaseAttrib breaks lockstep permanently.
local DESYNC_PROFILES = {
    {run = 1.00, turn = 1.00},
    {run = 1.20, turn = 0.82},
    {run = 0.80, turn = 1.24},
    {run = 1.32, turn = 0.90},
    {run = 0.72, turn = 1.15},
    {run = 1.12, turn = 0.75},
    {run = 0.88, turn = 1.32},
    {run = 1.26, turn = 1.08},
}

local function isSameDelegate(a, b)
    if not (a and b) then return false end
    if a == b then return true end
    local ok, eq = pcall(CS.System.Object.ReferenceEquals, a, b)
    return ok and eq == true
end

local function installAiDesyncHook()
    local dlg = CS.XFightDelegate
    if not (dlg and dlg.GetNpcBaseAttrib) then
        return false
    end
    -- Wait until XAttribManager.Init() has installed TryGetNpcBaseAttribs so we wrap the real delegate once.
    local attribMgr = rawget(_G, "XAttribManager")
    if attribMgr and type(attribMgr.IsInited) == "function" then
        local okInit, inited = pcall(attribMgr.IsInited)
        if okInit and not inited then
            return false
        end
    end

    state.desyncHook = function(npcTemplateId, level, ...)
        if state.inDesyncHook then
            return nil
        end
        local orig = state.origGetNpcBaseAttrib
        if not orig then return nil end
        state.inDesyncHook = true
        local okCall, arr = pcall(orig, npcTemplateId, level, ...)
        state.inDesyncHook = false
        if not okCall or not arr then return arr end

        local forgeState = rawget(_G, "XAscNetArenaForgeState")
        local armed = forgeState and forgeState.armed
        if not (armed and armed.active) then return arr end
        if forgeState.desyncAi == false then return arr end

        local fight = CS.XFight and CS.XFight.Instance or nil
        local fightStageId = fight and fight.FightData and fight.FightData.StageId or nil
        if fightStageId and armed.stageId and fightStageId ~= armed.stageId then
            return arr
        end

        local fightKey = fight or "preload"
        if state.desyncFightKey ~= fightKey then
            state.desyncFightKey = fightKey
            state.desyncSeen = {}
        end

        local seen = state.desyncSeen
        local count = (seen[npcTemplateId] or 0) + 1
        seen[npcTemplateId] = count
        if count <= 1 then return arr end

        local profile = DESYNC_PROFILES[((count - 1) % #DESYNC_PROFILES) + 1]
        local attribType = rawget(_G, "XNpcAttribType")
        if not attribType then return arr end

        pcall(function()
            local setBase = CS.XAttrib.SetBaseInArray
            local function scale(idx, mult)
                if not idx or idx < 0 or idx >= arr.Length then return end
                local cur = arr[idx]
                local val = cur and cur.Value or 0
                if val > 0 then
                    setBase(arr, idx, math.max(1, math.floor(val * mult + 0.5)))
                end
            end
            scale(attribType.RunSpeed, profile.run)
            scale(attribType.WalkSpeed, profile.run)
            scale(attribType.SprintSpeed, profile.run)
            scale(attribType.TurnRoundSpeed, profile.turn)
        end)

        return arr
    end

    -- Compare against the C#-boxed delegate read back after assignment (a Lua function is never == its XLua C# delegate).
    local current = dlg.GetNpcBaseAttrib
    if not isSameDelegate(current, state.boxedGetNpcBaseAttrib) then
        state.origGetNpcBaseAttrib = current
        state.wrappedGetNpcBaseAttrib = function(npcTemplateId, level, ...)
            return state.desyncHook(npcTemplateId, level, ...)
        end
        dlg.GetNpcBaseAttrib = state.wrappedGetNpcBaseAttrib
        state.boxedGetNpcBaseAttrib = dlg.GetNpcBaseAttrib
    end
    state.desyncWrapped = true
    return true
end

local ARENA_FORGE_MARK_INFO = {
    MaxPoint = 0,
    ShowEnemyHp = true,
    ShowMyHp = true,
    ShowGroup = true,
}

local function isArenaForgeSettlement(uiSelf)
    return uiSelf and uiSelf._WinData and uiSelf._WinData._AscNetArenaForge == true
end

-- Write into an XClass virtual table directly so overwriting methods under Debug=true
-- does not trip XClass.__newindex duplicate-definition errors (XCommon/XClass.lua).
local function getClassVtbl(cls)
    local getter = rawget(_G, "GetClassVirtualTable")
    if type(getter) == "function" then
        local vtbl = getter(cls)
        if type(vtbl) == "table" then
            return vtbl
        end
    end
    local mt = getmetatable(cls)
    if mt and type(mt.__index) == "function" and debug and debug.getupvalue then
        local i = 1
        while true do
            local name, val = debug.getupvalue(mt.__index, i)
            if not name then
                break
            end
            if name == "vtbl" and type(val) == "table" then
                return val
            end
            i = i + 1
        end
    end
    return nil
end

local function setClassField(cls, key, value)
    local vtbl = getClassVtbl(cls)
    if vtbl then
        rawset(vtbl, key, value)
    else
        cls[key] = value
    end
end

local function installArenaSettlementHook()
    local okReq, cls = pcall(require, "XUi/XUiArenaNew/XUiArenaResult/XUiArenaSettlement")
    if not (okReq and type(cls) == "table") then
        return false
    end
    local orig = cls._AscNetArenaForgeOrig
    if not orig then
        orig = {
            Refresh = cls._Refresh,
            AnimCb = cls._OnAnimationPlayScheduleCb,
            ReFight = cls.OnBtnReFightClick,
            Exit = cls.OnBtnExitFightClick,
        }
        setClassField(cls, "_AscNetArenaForgeOrig", orig)
    end
    setClassField(cls, "_AscNetArenaForgeHooked", true)

    local origRefresh = orig.Refresh
    local origAnimCb = orig.AnimCb
    local origReFight = orig.ReFight
    local origExit = orig.Exit

    setClassField(cls, "_Refresh", function(self)
        if not isArenaForgeSettlement(self) then
            return origRefresh(self)
        end
        local data = self._ResultData
        if not data then
            return
        end
        if self.TxtTitle and not XTool.UObjIsNil(self.TxtTitle) then
            local clearText = self._WinData._AscNetClearText or tr("clear")
            self.TxtTitle.text = tr("settle_title", tr("name"), clearText)
        end
        self:_InitDefaultValues()
        if self.BtnReFight then self.BtnReFight.gameObject:SetActiveEx(true) end
        if self.PanelNewRecord then self.PanelNewRecord.gameObject:SetActiveEx(false) end
        if self.PanelBossLoseHp then self.PanelBossLoseHp.gameObject:SetActiveEx(ARENA_FORGE_MARK_INFO.ShowEnemyHp) end
        if self.PanelSurplusHp then self.PanelSurplusHp.gameObject:SetActiveEx(ARENA_FORGE_MARK_INFO.ShowMyHp) end
        if self.PanelGroupCount then self.PanelGroupCount.gameObject:SetActiveEx(ARENA_FORGE_MARK_INFO.ShowGroup) end
        self:_UpdateHighScoreDisplay(data, ARENA_FORGE_MARK_INFO, true)
        self:_RefreshCharacterList()
        self:_StartAnimationDelay()
        self:_ClearAnimationPlayTimer()
        XScheduleManagerPro.ScheduleOnce(cls._OnAnimationPlayScheduleCb, self, 3 * XScheduleManagerPro.SECOND)
    end)

    setClassField(cls, "_OnAnimationPlayScheduleCb", function(self)
        if not isArenaForgeSettlement(self) then
            return origAnimCb(self)
        end
        if XTool.UObjIsNil(self.Transform) or not self._ResultData then
            return
        end
        self._AudioInfo = XLuaAudioManager.PlayAudioByType(
            XLuaAudioManager.SoundType.SFX,
            XLuaAudioManager.UiBasicsMusic.UiSettle_Win_Number
        )
        self:_PlayScoreAnimation(self._ResultData, ARENA_FORGE_MARK_INFO)
    end)

    setClassField(cls, "OnBtnReFightClick", function(self)
        if not isArenaForgeSettlement(self) then
            return origReFight(self)
        end
        if self._IsInAnimationDelay then
            return
        end
        self:_StopAudio()
        local stageId = self._WinData.StageId or (self._WinData.SettleData and self._WinData.SettleData.StageId)
        -- Suppress the CallShowReward that ExitForClient triggers when tearing down the finished fight.
        state.arenaSettlementShown = true
        self:Hide()
        if CS.XFight and CS.XFight.Instance then
            pcall(CS.XFight.ExitForClient, true)
        end
        if stageId and stageId > 0 then
            local team = nil
            pcall(function()
                local rootId = XMVCA.XReform and XMVCA.XReform:GetRootStageId(stageId) or stageId
                team = XDataCenter.Reform2ndManager and XDataCenter.Reform2ndManager.GetTeam(rootId) or nil
            end)
            XLuaUiManager.PopThenOpen("UiBattleRoleRoom", stageId, team)
        else
            self:Close()
        end
    end)

    setClassField(cls, "OnBtnExitFightClick", function(self)
        if not isArenaForgeSettlement(self) then
            return origExit(self)
        end
        if self._IsInAnimationDelay then
            return
        end
        self:_StopAudio()
        if CS.XFight and CS.XFight.Instance then
            pcall(CS.XFight.ExitForClient, true)
        end
        self:Close()
        if XTipManager and XTipManager.Execute then
            XTipManager.Execute()
        end
    end)

    return true
end

local function openArenaForgeSettlement(winData)
    if not winData then
        return false
    end
    state.arenaSettlementShown = true
    state.arenaPendingWinData = nil
    state.arenaPendingSince = nil
    state.arenaBehaviorExitFired = false
    state.arenaFallbackExitAt = nil
    pcall(installArenaSettlementHook)
    local mvca = rawget(_G, "XMVCA")
    if mvca and mvca.XFuben and mvca.XFuben.SetMouseVisible then
        pcall(mvca.XFuben.SetMouseVisible, mvca.XFuben)
    end
    XLuaUiManager.Open("UiArenaSettlement", winData)
    return true
end

local function installAutoExitAndSettleHooks()
    local mvca = rawget(_G, "XMVCA")
    local fuben = mvca and mvca.XFuben
    if not fuben then
        return false
    end

    -- 1. Keep the 3D fight scene alive on the character's win pose (like War Zone) for armed Arena Forge stages.
    if type(fuben.CallCustomFunc) == "function" and fuben.CallCustomFunc ~= state.wrappedCallCustomFunc then
        local origCustom = fuben.CallCustomFunc
        state.origCallCustomFunc = origCustom
        state.wrappedCallCustomFunc = function(self, fubenType, funcKey, ...)
            if funcKey == "CheckAutoExitFight" then
                local stageId = select(1, ...)
                local armed = getArmedInfo()
                if armed and (not armed.stageId or stageId == armed.stageId) then
                    return true, false
                end
            end
            return origCustom(self, fubenType, funcKey, ...)
        end
        fuben.CallCustomFunc = state.wrappedCallCustomFunc
    end

    -- 2. Capture FightSettleResponse via XFubenModel (survives login/relog unlike XEventManager).
    local model = fuben._Model
    if model and type(model.SetFubenSettleResult) == "function" and model.SetFubenSettleResult ~= state.wrappedSetSettleResult then
        local origSet = model.SetFubenSettleResult
        state.origSetSettleResult = origSet
        state.wrappedSetSettleResult = function(self, res)
            origSet(self, res)
            local armed = getArmedInfo()
            local settleData = res and res.Settle
            if not (armed and settleData and (not armed.stageId or settleData.StageId == armed.stageId)) then
                return
            end
            if not (settleData.IsWin and settleData.ArenaResult) then
                -- Loss / force-exit while AutoExitFight=false: exit 3D scene so normal lose flow runs.
                if CS.XFight and CS.XFight.Instance then
                    if state.arenaBehaviorExitFired then
                        state.arenaBehaviorExitFired = false
                        pcall(CS.XFight.ExitForClient, true)
                    else
                        state.arenaFallbackExitAt = U.Time.realtimeSinceStartup + 1.5
                    end
                end
                return
            end
            local clearText = (state.lastFightFrames and state.lastFightFrames > 0)
                and string.format("%.2fs", state.lastFightFrames / 20.0)
                or string.format("%ds", tonumber(settleData.ArenaResult.FightTime) or 0)
            local okWin, winData = pcall(function()
                local beginData = fuben.GetFightBeginData and fuben:GetFightBeginData() or {}
                if fuben.GetChallengeWinData then
                    return fuben:GetChallengeWinData(beginData, settleData)
                end
                return { SettleData = settleData, StageId = settleData.StageId }
            end)
            if not (okWin and type(winData) == "table") then
                winData = { SettleData = settleData, StageId = settleData.StageId }
            end
            winData._AscNetArenaForge = true
            winData._AscNetClearText = clearText
            if state.arenaBehaviorExitFired then
                openArenaForgeSettlement(winData)
            else
                state.arenaPendingWinData = winData
                state.arenaPendingSince = U.Time.realtimeSinceStartup
            end
        end
        model.SetFubenSettleResult = state.wrappedSetSettleResult
    end

    -- 3. Open UiArenaSettlement when the win pose finishes (EVENT_BEHAVIOR_DO_EXIT_FIGHT) over the live 3D frame.
    local csEv = rawget(_G, "CsXGameEventManager") and CsXGameEventManager.Instance
    local csEvId = CS.XEventId and CS.XEventId.EVENT_BEHAVIOR_DO_EXIT_FIGHT
    if csEv and csEvId and not state.behaviorExitHandler then
        state.behaviorExitHandler = function(_, args)
            local stageId = (args and args.Length and args.Length > 0) and args[0] or nil
            local armed = getArmedInfo()
            if not (armed and stageId and (not armed.stageId or stageId == armed.stageId)) then
                return
            end
            if state.arenaPendingWinData then
                openArenaForgeSettlement(state.arenaPendingWinData)
            else
                state.arenaBehaviorExitFired = true
            end
        end
        csEv:RegisterEvent(csEvId, state.behaviorExitHandler)
    end

    -- 4. Suppress duplicate CallShowReward when ExitForClient tears down after UiArenaSettlement; fallback if needed.
    -- Use indirect impl so hot-reloading updates the active wrapper without re-wrapping.
    if type(fuben.CallShowReward) == "function" then
        state.callShowRewardImpl = function(self, winData, playEndStory)
            local armed = getArmedInfo()
            local settleData = winData and winData.SettleData
            if armed and settleData and settleData.ArenaResult
                and (not armed.stageId or winData.StageId == armed.stageId) then
                if state.arenaSettlementShown then
                    state.arenaSettlementShown = false
                    return
                end
                local clearText = (state.lastFightFrames and state.lastFightFrames > 0)
                    and string.format("%.2fs", state.lastFightFrames / 20.0)
                    or string.format("%ds", tonumber(settleData.ArenaResult.FightTime) or 0)
                winData._AscNetArenaForge = true
                winData._AscNetClearText = clearText
                openArenaForgeSettlement(winData)
                return
            end
            return state.origCallShowReward(self, winData, playEndStory)
        end
        if fuben.CallShowReward ~= state.wrappedCallShowReward then
            state.origCallShowReward = fuben.CallShowReward
            state.wrappedCallShowReward = function(self, winData, playEndStory)
                return state.callShowRewardImpl(self, winData, playEndStory)
            end
            fuben.CallShowReward = state.wrappedCallShowReward
        end
    end
    return true
end

local function skinSettleWin(armed, clearText)
    local ui = XLuaUiManager and XLuaUiManager.FindTopUi and XLuaUiManager.FindTopUi("UiReformCombatSettleWin")
    local luaUi = ui and ui.UiProxy and ui.UiProxy.UiLuaTable
    if not (luaUi and luaUi.TxtTitle and not XTool.UObjIsNil(luaUi.TxtTitle)) then
        return false
    end
    local weightOk = not (luaUi.TxtWeight and not XTool.UObjIsNil(luaUi.TxtWeight))
        or luaUi.TxtWeight.text == clearText
    if luaUi.TxtTitle.text == tr("name") and weightOk then
        return true
    end

    luaUi.TxtTitle.text = tr("name")
    if luaUi.TxtDiffTitle and not XTool.UObjIsNil(luaUi.TxtDiffTitle) then
        luaUi.TxtDiffTitle.text = tr("rush_title", armed.waves or 1, armed.enemies or 1)
    end
    if luaUi.TxtWeight and not XTool.UObjIsNil(luaUi.TxtWeight) then
        luaUi.TxtWeight.text = clearText
    end
    if luaUi.TxtRewardTip and not XTool.UObjIsNil(luaUi.TxtRewardTip) then
        luaUi.TxtRewardTip.gameObject:SetActiveEx(true)
        luaUi.TxtRewardTip.text = armed.code or tr("clear_tip")
    end
    -- Relabel the "Wish Mass Achieved" header wherever it sits in the settle prefab hierarchy.
    local rootTf = luaUi.Transform or (luaUi.GameObject and luaUi.GameObject.transform)
    if rootTf then
        local texts = rootTf:GetComponentsInChildren(typeof(U.UI.Text), true)
        if texts then
            for i = 0, texts.Length - 1 do
                local t = texts[i]
                if t and t ~= luaUi.TxtTitle and t ~= luaUi.TxtDiffTitle and t ~= luaUi.TxtWeight and t ~= luaUi.TxtRewardTip then
                    local s = tostring(t.text or "")
                    if s:find("Wish Mass", 1, true) or s:find("质量", 1, true) or s:find("重量", 1, true) then
                        t.text = tr("clear_time")
                    end
                end
            end
        end
    end
    return true
end

local function poll()
    -- Check live references rather than one-shot booleans: XDataCenter.Init() and XAttribManager.Init()
    -- can replace FubenManagerEx or CS.XFightDelegate.GetNpcBaseAttrib after XLoginManager boot / relog.
    local data = rawget(_G, "XDataCenter")
    local fubenEx = data and data.FubenManagerEx
    if fubenEx and type(fubenEx.GetManagers) == "function" and fubenEx.GetManagers ~= state.wrappedGetManagers then
        pcall(installChallengeCard)
    end
    local dlg = CS.XFightDelegate
    if dlg and dlg.GetNpcBaseAttrib and not isSameDelegate(dlg.GetNpcBaseAttrib, state.boxedGetNpcBaseAttrib) then
        pcall(installAiDesyncHook)
    end
    local mvca = rawget(_G, "XMVCA")
    local fuben = mvca and mvca.XFuben
    if fuben and (fuben.CallShowReward ~= state.wrappedCallShowReward
        or fuben.CallCustomFunc ~= state.wrappedCallCustomFunc
        or (fuben._Model and fuben._Model.SetFubenSettleResult ~= state.wrappedSetSettleResult)) then
        pcall(installAutoExitAndSettleHooks)
    end
    -- Track active Arena Forge fight frame count & skin UiReformCombatSettleWin directly when it opens
    -- (XFuben captures XReform2ndManager.ShowReward at boot, so direct UI detection is immune to hook order).
    local forgeState = rawget(_G, "XAscNetArenaForgeState")
    local armed = forgeState and forgeState.armed
    if armed and armed.active then
        local fight = CS.XFight and CS.XFight.Instance or nil
        if fight and fight.FightData and (not armed.stageId or fight.FightData.StageId == armed.stageId) then
            if state.activeFight ~= fight then
                state.activeFight = fight
                state.arenaPendingWinData = nil
                state.arenaPendingSince = nil
                state.arenaBehaviorExitFired = false
                state.arenaSettlementShown = false
                state.arenaFallbackExitAt = nil
            end
            local okF, frame = pcall(function() return fight.Frame end)
            local frameNum = okF and tonumber(frame) or 0
            if frameNum > 0 then
                state.lastFightFrames = frameNum
            end
            if armed.bgmCueId and state.bgmAppliedFight ~= fight and frameNum >= 5 then
                state.bgmAppliedFight = fight
                local audio = rawget(_G, "XLuaAudioManager")
                if audio and audio.PlayAudioByType and audio.SoundType then
                    pcall(audio.PlayAudioByType, audio.SoundType.Music, armed.bgmCueId)
                end
            end
        end
        -- Safety fallback: if EVENT_BEHAVIOR_DO_EXIT_FIGHT doesn't fire on a multi-boss / non-standard stage,
        -- open UiArenaSettlement (or exit on loss) after the 1.5s win-pose beat so the player is never stuck.
        local nowRt = U.Time.realtimeSinceStartup
        if state.arenaPendingWinData and not state.arenaSettlementShown
            and state.arenaPendingSince and (nowRt - state.arenaPendingSince) >= 1.5 then
            pcall(openArenaForgeSettlement, state.arenaPendingWinData)
        elseif state.arenaFallbackExitAt and nowRt >= state.arenaFallbackExitAt then
            state.arenaFallbackExitAt = nil
            if CS.XFight and CS.XFight.Instance then
                pcall(CS.XFight.ExitForClient, true)
            end
        end
        local clearText = (state.lastFightFrames and state.lastFightFrames > 0)
            and string.format("%.2fs", state.lastFightFrames / 20.0)
            or tr("clear")
        pcall(skinSettleWin, armed, clearText)
    end
    local input, key = U.Input, U.KeyCode
    if input.GetKeyDown(key.F)
        and (input.GetKey(key.LeftControl) or input.GetKey(key.RightControl))
        and (input.GetKey(key.LeftShift) or input.GetKey(key.RightShift)) then
        forge().Toggle()
    end
end

local function guarded()
    local ok, err = xpcall(poll, debug.traceback)
    if not ok then XLog.Error("Arena Forge hotkey: " .. tostring(err)) end
end

local function install()
    local okCard, errCard = pcall(installChallengeCard)
    if not okCard then XLog.Error("Arena Forge: Regular Challenge hook failed: " .. tostring(errCard)) end
    local okDesync, errDesync = pcall(installAiDesyncHook)
    if not okDesync then XLog.Error("Arena Forge: AI Desync hook failed: " .. tostring(errDesync)) end
    local okSettle, errSettle = pcall(installAutoExitAndSettleHooks)
    if not okSettle then XLog.Error("Arena Forge: settle hooks failed: " .. tostring(errSettle)) end
    pcall(installArenaSettlementHook)

    local ok, err = pcall(XAscNetSubMenu.Add, {
        key = "ascnet-arena-forge",
        skipId = ARENA_FORGE_ID,
        title = tr("name"),
        subtitle = tr("tip_default"),
        icon = FALLBACK_ICON,
        open = function() forge().Open() end,
    })
    if not ok then XLog.Error("Arena Forge: no second-menu button: " .. tostring(err)) end

    -- Same bridge the game's XSceneAnimPlayer uses; independent of XScheduleManager, which boot clears.
    if not (state.behaviour and pcall(function() return state.behaviour.enabled end)) then
        local go = U.GameObject("AscNetArenaForgeHotkey")
        U.Object.DontDestroyOnLoad(go)
        state.behaviour = go:AddComponent(typeof(CS.XLuaBehaviour))
    end
    state.behaviour.LuaLateUpdate = guarded
end

local ok, err = pcall(install)
if not ok then XLog.Error("Arena Forge boot failed: " .. tostring(err)) end
return Boot
