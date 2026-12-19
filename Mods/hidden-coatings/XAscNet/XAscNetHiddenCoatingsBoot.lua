-- Hidden Coatings boot: required by core's XAscNetModList at game start.
-- Bypasses client-side 2030/2099 ShowTimeStr/EffectTimeStr/AvailableTimeStr gates for region-gated cosmetics
-- whose full models, textures, and icons are already shipped in the Global client:
--   Character coatings (3): 6210307 Azure Apocalypse (Blue Rose), 6510306 Summer Triangle, 6310108 Liv: Eclipse Star of Life
--   Weapon coatings (3):    12020002 Lupercalia, 12020003 Shadowforged - Dying Light, 12190002 Starry Capriccio
--   Profile portraits (52): all 2030/2099 HeadPortrait entries with verified bundle textures
--   Chat board (1):         25000005 Celestial Punch
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local Boot = {}

local UNLOCKED_IDS = {
    [6210307] = true,
    [6510306] = true,
    [6310108] = true,
}

local UNLOCKED_LIST = { 6210307, 6510306, 6310108 }

local UNLOCKED_WEAPON_IDS = {
    [12020002] = true,
    [12020003] = true,
    [12190002] = true,
}

local UNLOCKED_WEAPON_LIST = { 12020002, 12020003, 12190002 }

local UNLOCKED_PORTRAIT_IDS = {
    [9010216] = true, [9010222] = true, [9090003] = true, [9090004] = true,
    [9090007] = true, [9091003] = true, [9091005] = true, [9091006] = true,
    [9091007] = true, [9091009] = true, [9091011] = true, [9091014] = true,
    [9091016] = true, [9091017] = true, [9091018] = true, [9091019] = true,
    [9091022] = true, [9091023] = true, [9091024] = true, [9091031] = true,
    [9090027] = true, [9090101] = true, [9090106] = true, [9090107] = true,
    [9090108] = true, [9090109] = true, [9053005] = true, [9053001] = true,
    [9053003] = true, [9053006] = true, [9053007] = true, [9053008] = true,
    [9053009] = true, [9053010] = true, [9053011] = true, [9053012] = true,
    [9053013] = true, [9053014] = true, [9053015] = true, [9053016] = true,
    [9053017] = true, [9053018] = true, [9053019] = true, [9053020] = true,
    [9053021] = true, [9053022] = true, [9053023] = true, [9053024] = true,
    [9053025] = true, [9053026] = true, [9053027] = true, [9053028] = true,
}

local UNLOCKED_CHATBOARD_LIST = { 25000005 }

-- Keep wrapper references in _G so hot reload neither double-wraps nor loses originals.
local state = rawget(_G, "XAscNetHiddenCoatingsState")
if not state then
    state = {}
    rawset(_G, "XAscNetHiddenCoatingsState", state)
end

local function getFashionCfg(id)
    local configs = rawget(_G, "XFashionConfigs")
    if not configs then return nil end
    if type(configs.GetFashionCfgById) == "function" then
        local ok, cfg = pcall(configs.GetFashionCfgById, id)
        if ok then return cfg end
    end
    if type(configs.GetFashionTemplates) == "function" then
        local ok, all = pcall(configs.GetFashionTemplates)
        if ok and type(all) == "table" then return all[id] end
    end
    return nil
end

local function sortStatusPriority(fm, status)
    local fs = fm.FashionStatus
    if not fs then return status or 0 end
    if status == fs.Dressed then return 4 end
    if status == fs.Lock then return 3 end
    if status == fs.UnLock then return 2 end
    if status == fs.UnOwned then return 1 end
    return 0
end

state.isFashionInTimeImpl = function(id, ...)
    if UNLOCKED_IDS[id] then
        return true
    end
    return state.origIsFashionInTime(id, ...)
end

state.getAllFashionTemplateInTimeImpl = function(...)
    local dict = state.origGetAllFashionTemplateInTime(...)
    if type(dict) ~= "table" then return dict end
    local xtool = rawget(_G, "XTool")
    for _, id in ipairs(UNLOCKED_LIST) do
        if not dict[id] then
            local cfg = getFashionCfg(id)
            if cfg then
                dict[id] = (xtool and type(xtool.Clone) == "function") and xtool.Clone(cfg) or cfg
            end
        end
    end
    return dict
end

state.getCurrentTimeFashionByCharIdImpl = function(charId, ...)
    local list = state.origGetCurrentTimeFashionByCharId(charId, ...)
    if type(list) ~= "table" then return list end
    local present = {}
    for i = 1, #list do
        present[list[i]] = true
    end
    local added = false
    for _, id in ipairs(UNLOCKED_LIST) do
        if not present[id] then
            local cfg = getFashionCfg(id)
            if cfg and cfg.CharacterId == charId and not cfg.DefaultHide then
                list[#list + 1] = id
                present[id] = true
                added = true
            end
        end
    end
    if added and #list > 1 then
        local fm = rawget(_G, "XDataCenter") and XDataCenter.FashionManager
        if fm and type(fm.GetFashionStatus) == "function" and type(fm.GetFashionPriority) == "function" then
            table.sort(list, function(a, b)
                local s1, s2 = fm.GetFashionStatus(a), fm.GetFashionStatus(b)
                if s1 ~= s2 then
                    return sortStatusPriority(fm, s1) > sortStatusPriority(fm, s2)
                end
                return fm.GetFashionPriority(a) > fm.GetFashionPriority(b)
            end)
        end
    end
    return list
end

local function wrapFashionManager()
    local data = rawget(_G, "XDataCenter")
    local fm = data and data.FashionManager
    if not fm then return false end
    if type(fm.IsFashionInTime) == "function" and fm.IsFashionInTime ~= state.wrappedIsFashionInTime then
        state.origIsFashionInTime = fm.IsFashionInTime
        state.wrappedIsFashionInTime = function(id, ...)
            return state.isFashionInTimeImpl(id, ...)
        end
        fm.IsFashionInTime = state.wrappedIsFashionInTime
    end
    if type(fm.GetAllFashionTemplateInTime) == "function" and fm.GetAllFashionTemplateInTime ~= state.wrappedGetAllFashionTemplateInTime then
        state.origGetAllFashionTemplateInTime = fm.GetAllFashionTemplateInTime
        state.wrappedGetAllFashionTemplateInTime = function(...)
            return state.getAllFashionTemplateInTimeImpl(...)
        end
        fm.GetAllFashionTemplateInTime = state.wrappedGetAllFashionTemplateInTime
    end
    if type(fm.GetCurrentTimeFashionByCharId) == "function" and fm.GetCurrentTimeFashionByCharId ~= state.wrappedGetCurrentTimeFashionByCharId then
        state.origGetCurrentTimeFashionByCharId = fm.GetCurrentTimeFashionByCharId
        state.wrappedGetCurrentTimeFashionByCharId = function(charId, ...)
            return state.getCurrentTimeFashionByCharIdImpl(charId, ...)
        end
        fm.GetCurrentTimeFashionByCharId = state.wrappedGetCurrentTimeFashionByCharId
    end
    return true
end

state.getWeaponFashionBeginTimeImpl = function(fashionId, ...)
    if UNLOCKED_WEAPON_IDS[fashionId] then
        return 0
    end
    return state.origGetWeaponFashionBeginTime(fashionId, ...)
end

state.getWeaponFashionResTemplatesInTimeImpl = function(...)
    local dict = state.origGetWeaponFashionResTemplatesInTime(...)
    if type(dict) ~= "table" then return dict end
    local wf = rawget(_G, "XWeaponFashionConfigs")
    if not (wf and type(wf.GetWeaponFashionResTemplates) == "function") then return dict end
    local ok, all = pcall(wf.GetWeaponFashionResTemplates)
    if not (ok and type(all) == "table") then return dict end
    for _, id in ipairs(UNLOCKED_WEAPON_LIST) do
        if not dict[id] and all[id] then
            dict[id] = all[id]
        end
    end
    return dict
end

local function wrapWeaponFashionConfigs()
    local wf = rawget(_G, "XWeaponFashionConfigs")
    if not wf then return false end
    if type(wf.GetFashionBeginTime) == "function" and wf.GetFashionBeginTime ~= state.wrappedGetWeaponFashionBeginTime then
        state.origGetWeaponFashionBeginTime = wf.GetFashionBeginTime
        state.wrappedGetWeaponFashionBeginTime = function(fashionId, ...)
            return state.getWeaponFashionBeginTimeImpl(fashionId, ...)
        end
        wf.GetFashionBeginTime = state.wrappedGetWeaponFashionBeginTime
    end
    if type(wf.GetWeaponFashionResTemplatesInTime) == "function" and wf.GetWeaponFashionResTemplatesInTime ~= state.wrappedGetWeaponFashionResTemplatesInTime then
        state.origGetWeaponFashionResTemplatesInTime = wf.GetWeaponFashionResTemplatesInTime
        state.wrappedGetWeaponFashionResTemplatesInTime = function(...)
            return state.getWeaponFashionResTemplatesInTimeImpl(...)
        end
        wf.GetWeaponFashionResTemplatesInTime = state.wrappedGetWeaponFashionResTemplatesInTime
    end
    return true
end

state.checkPortraitHideTimeImpl = function(id, ...)
    if UNLOCKED_PORTRAIT_IDS[id] then
        return false
    end
    return state.origCheckPortraitHideTime(id, ...)
end

local function wrapHeadPortraitManager()
    local data = rawget(_G, "XDataCenter")
    local hp = data and data.HeadPortraitManager
    if not hp then return false end
    if type(hp.CheckIsHideTime) == "function" and hp.CheckIsHideTime ~= state.wrappedCheckPortraitHideTime then
        state.origCheckPortraitHideTime = hp.CheckIsHideTime
        state.wrappedCheckPortraitHideTime = function(id, ...)
            return state.checkPortraitHideTimeImpl(id, ...)
        end
        hp.CheckIsHideTime = state.wrappedCheckPortraitHideTime
    end
    return true
end

state.getShowedChatBoardCfgListImpl = function(...)
    local list = state.origGetShowedChatBoardCfgList(...)
    if type(list) ~= "table" then return list end
    local chatCfg = rawget(_G, "XChatConfigs")
    if not (chatCfg and type(chatCfg.GetChatBoardCfg) == "function") then return list end
    local ok, all = pcall(chatCfg.GetChatBoardCfg)
    if not (ok and type(all) == "table") then return list end
    local present = {}
    for i = 1, #list do
        if type(list[i]) == "table" and list[i].Id ~= nil then
            present[list[i].Id] = true
        end
    end
    local added = false
    for _, id in ipairs(UNLOCKED_CHATBOARD_LIST) do
        if not present[id] and all[id] then
            list[#list + 1] = all[id]
            present[id] = true
            added = true
        end
    end
    if added and #list > 1 then
        local cm = rawget(_G, "XDataCenter") and XDataCenter.ChatManager
        if cm and type(cm.CheckChatBoardIsLockById) == "function" then
            table.sort(list, function(a, b)
                local ua = not cm.CheckChatBoardIsLockById(a.Id)
                local ub = not cm.CheckChatBoardIsLockById(b.Id)
                if ua ~= ub then return ua end
                if a.Priority ~= b.Priority then return (a.Priority or 0) > (b.Priority or 0) end
                return (a.Id or 0) < (b.Id or 0)
            end)
        end
    end
    return list
end

local function wrapChatManager()
    local data = rawget(_G, "XDataCenter")
    local cm = data and data.ChatManager
    if not cm then return false end
    if type(cm.GetShowedChatBoardCfgList) == "function" and cm.GetShowedChatBoardCfgList ~= state.wrappedGetShowedChatBoardCfgList then
        state.origGetShowedChatBoardCfgList = cm.GetShowedChatBoardCfgList
        state.wrappedGetShowedChatBoardCfgList = function(...)
            return state.getShowedChatBoardCfgListImpl(...)
        end
        cm.GetShowedChatBoardCfgList = state.wrappedGetShowedChatBoardCfgList
    end
    return true
end

local function wrapAll()
    wrapFashionManager()
    wrapWeaponFashionConfigs()
    wrapHeadPortraitManager()
    wrapChatManager()
end

local function install()
    XAscNetSubMenu.OnInitDependency("hidden-coatings", wrapAll)
    wrapAll()
end

local ok, err = pcall(install)
if not ok then
    XLog.Error("AscNet Hidden Coatings boot failed: " .. tostring(err))
end
return Boot
