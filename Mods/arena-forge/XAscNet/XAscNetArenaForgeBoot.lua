-- Arena Forge boot: required by core's XAscNetModList at game start (every installed XAscNet/*Boot module is).
-- Integrates Arena Forge into Battle -> Challenge -> Regular Challenge, registers the main screen's second-menu entry,
-- and binds the Ctrl+Shift+F hotkey; the UI loads on first use. Never throws.
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local U = CS.UnityEngine
local Boot = {}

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
            Name = "Arena Forge",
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
        return "Arena Forge"
    end

    function mgr:ExGetIcon()
        return resolveBannerIcon()
    end

    function mgr:ExGetProgressTip()
        local armed = getArmedInfo()
        if armed then
            return string.format("Armed: %dW / %d Enemies", armed.waves or 1, armed.enemies or 1)
        end
        return "Custom Boss Rush"
    end

    function mgr:ExGetRunningTimeStr()
        if getArmedInfo() then
            return "Armed"
        end
        return "Always Open"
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

local function skinSettleWin(pending)
    local ui = XLuaUiManager and XLuaUiManager.FindTopUi and XLuaUiManager.FindTopUi("UiReformCombatSettleWin")
    local luaUi = ui and ui.UiProxy and ui.UiProxy.UiLuaTable
    if not (luaUi and luaUi.TxtTitle and not XTool.UObjIsNil(luaUi.TxtTitle)) then
        return false
    end

    local armed = pending.armed
    luaUi.TxtTitle.text = "Arena Forge"
    if luaUi.TxtDiffTitle and not XTool.UObjIsNil(luaUi.TxtDiffTitle) then
        luaUi.TxtDiffTitle.text = string.format("Custom Boss Rush  •  %d Wave(s), %d Boss(es)",
            armed.waves or 1, armed.enemies or 1)
    end
    if luaUi.TxtWeight and not XTool.UObjIsNil(luaUi.TxtWeight) then
        luaUi.TxtWeight.text = pending.clearText
        local parent = luaUi.TxtWeight.transform and luaUi.TxtWeight.transform.parent
        if parent then
            local UI = U.UI
            for i = 0, parent.childCount - 1 do
                local ch = parent:GetChild(i)
                local t = ch:GetComponent(typeof(UI.Text))
                if t and t ~= luaUi.TxtWeight and t ~= luaUi.TxtRewardTip then
                    t.text = "CLEAR TIME"
                end
            end
        end
    end
    if luaUi.TxtRewardTip and not XTool.UObjIsNil(luaUi.TxtRewardTip) then
        luaUi.TxtRewardTip.gameObject:SetActiveEx(true)
        luaUi.TxtRewardTip.text = armed.code or "Arena Forge Clear"
    end
    return true
end

local function installSettleHook()
    local data = rawget(_G, "XDataCenter")
    local reform = data and data.Reform2ndManager
    if not (reform and type(reform.ShowReward) == "function") then
        return false
    end

    state.showRewardHook = function(winData, ...)
        local orig = state.origShowReward
        local ret = orig(winData, ...)

        local forgeState = rawget(_G, "XAscNetArenaForgeState")
        local armed = forgeState and forgeState.armed
        local stageId = winData and winData.StageId
        if armed and armed.active and (not armed.stageId or stageId == armed.stageId) then
            local clearText = "CLEAR"
            local sd = winData and winData.SettleData
            if sd then
                local useTime = tonumber(sd.UseTime) or tonumber(sd.FightTime)
                if useTime and useTime > 0 then
                    clearText = string.format("%.2fs", useTime > 1000 and (useTime / 1000) or useTime)
                elseif tonumber(sd.SettleFrame) and tonumber(sd.StartFrame) then
                    local frames = math.max(0, tonumber(sd.SettleFrame) - tonumber(sd.StartFrame) - (tonumber(sd.PauseFrame) or 0))
                    clearText = string.format("%.2fs", frames / 20.0)
                end
            end
            if clearText == "CLEAR" then
                local okF, frame = pcall(function() return CS.XFight.Instance and CS.XFight.Instance.Frame end)
                if okF and tonumber(frame) and tonumber(frame) > 0 then
                    clearText = string.format("%.2fs", tonumber(frame) / 20.0)
                end
            end
            state.pendingSettleSkin = {
                armed = armed,
                clearText = clearText,
                expiresAt = U.Time.unscaledTime + 5.0,
            }
        end
        return ret
    end

    if reform.ShowReward ~= state.wrappedShowReward then
        state.origShowReward = reform.ShowReward
        state.wrappedShowReward = function(winData, ...)
            return state.showRewardHook(winData, ...)
        end
        reform.ShowReward = state.wrappedShowReward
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
    local reform = data and data.Reform2ndManager
    if reform and type(reform.ShowReward) == "function" and reform.ShowReward ~= state.wrappedShowReward then
        pcall(installSettleHook)
    end
    local dlg = CS.XFightDelegate
    if dlg and dlg.GetNpcBaseAttrib and not isSameDelegate(dlg.GetNpcBaseAttrib, state.boxedGetNpcBaseAttrib) then
        pcall(installAiDesyncHook)
    end
    if state.pendingSettleSkin then
        local okSkin, done = pcall(skinSettleWin, state.pendingSettleSkin)
        if (okSkin and done) or U.Time.unscaledTime > (state.pendingSettleSkin.expiresAt or 0) then
            state.pendingSettleSkin = nil
        end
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

    local ok, err = pcall(XAscNetSubMenu.Add, {
        key = "ascnet-arena-forge",
        skipId = ARENA_FORGE_ID,
        title = "Arena Forge",
        subtitle = "Custom Boss Rush",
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
