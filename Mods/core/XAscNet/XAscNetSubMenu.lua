-- Main-screen second menu ("GM Menu" / "Mod List" next to Official Site / Swap Team).
-- Pre-7.0 UiMain reads system entries from XUiConfigs.GetSystemSubMenuList() and operate entries from
-- XDataCenter.NoticeManager.GetMainUiSubMenu() (overwriting SubMenuType to Operate on the latter).
-- 7.0+ UiMain (XUiMainSubMenuList:Refresh) reads ONLY XDataCenter.NoticeManager.GetMainUiSubMenu() and
-- dispatches by row.SubMenuType (XUiGridMainSubMenu).
-- Clicking a system entry calls XFunctionManager.SkipInterface(skipId); skip ids must not exist in SkipFunctional.tab.
-- This module is the only code that wraps those functions. The registry lives in _G so hot reload neither
-- double-wraps nor loses entries, and XDataCenter.InitDependency is wrapped so NoticeManager stays wrapped across boot/relog.
local XAscNetSubMenu = {}
local state = rawget(_G, "XAscNetSubMenuState")
if not state then
    state = {entries = {}, order = {}, bySkipId = {}, wrapped = false, initHooks = {}, initHookOrder = {}}
    rawset(_G, "XAscNetSubMenuState", state)
end
if not state.initHooks then state.initHooks = {} end
if not state.initHookOrder then state.initHookOrder = {} end

local function systemSubMenuType()
    local configs = rawget(_G, "XUiConfigs")
    return (configs and configs.SubMenuType and configs.SubMenuType.System) or 1
end

local function usesNoticeSubMenu()
    if package.loaded["XUi/XUiMain/Entries/XUiMainSubMenuList"] ~= nil then
        return true
    end
    local mvca = rawget(_G, "XMVCA")
    if mvca and mvca.XMainUiSkin ~= nil then
        return true
    end
    local moduleId = rawget(_G, "ModuleId")
    return moduleId ~= nil and moduleId.XMainUiSkin ~= nil
end

local function appendEntries(entries)
    local out = {}
    local seenSkipIds = {}
    local seenRows = {}
    if type(entries) == "table" then
        for i = 1, #entries do
            local item = entries[i]
            out[i] = item
            if type(item) == "table" then
                seenRows[item] = true
                if item.SkipId ~= nil then seenSkipIds[item.SkipId] = true end
                if item.Id ~= nil then seenSkipIds[item.Id] = true end
            end
        end
    end
    local sysType = systemSubMenuType()
    for _, key in ipairs(state.order) do
        local entry = state.entries[key]
        if entry and entry.row then
            if entry.row.SubMenuType == nil then
                entry.row.SubMenuType = sysType
            end
            if not seenRows[entry.row] and not seenSkipIds[entry.skipId] then
                out[#out + 1] = entry.row
                seenRows[entry.row] = true
                seenSkipIds[entry.skipId] = true
            end
        end
    end
    return out
end

state.skipImpl = function(id, ...)
    local entry = state.bySkipId[id]
    if not entry then return state.origSkip(id, ...) end
    local ok, err = xpcall(entry.open, debug.traceback)
    if not ok then XLog.Error("AscNet second menu '" .. entry.key .. "': " .. tostring(err)) end
    return true
end

state.systemListImpl = function(...)
    return appendEntries(state.origSystemList(...))
end

state.noticeSubMenuImpl = function(...)
    local entries = state.origNoticeGetMainUiSubMenu(...)
    if not usesNoticeSubMenu() then
        return entries
    end
    return appendEntries(entries)
end

local function wrapNoticeManager()
    local data = rawget(_G, "XDataCenter")
    local notice = data and data.NoticeManager
    if not (notice and type(notice.GetMainUiSubMenu) == "function") then
        return false
    end
    if notice.GetMainUiSubMenu ~= state.wrappedNoticeGetMainUiSubMenu then
        state.origNoticeGetMainUiSubMenu = notice.GetMainUiSubMenu
        state.wrappedNoticeGetMainUiSubMenu = function(...)
            return state.noticeSubMenuImpl(...)
        end
        notice.GetMainUiSubMenu = state.wrappedNoticeGetMainUiSubMenu
    end
    return true
end

state.calcTextWidthImpl = function(textObj, ...)
    if textObj == nil then
        return 0
    end
    -- 7.0 UiMainDefault binds TxtMessageContent to XUiRichTextCustomRender (no GetGenerationSettings);
    -- without this guard XUiMainPanelChat:OnEnable throws and aborts XUiMain:OnEnable before daily sign-in runs.
    local okHas, fn = pcall(function() return textObj.GetGenerationSettings end)
    if okHas and type(fn) == "function" then
        return state.origCalcTextWidth(textObj, ...)
    end
    local okWidth, width = pcall(function() return textObj.preferredWidth end)
    if okWidth and type(width) == "number" then
        return math.ceil(width)
    end
    return 0
end

local function wrapCalcTextWidth()
    local helper = rawget(_G, "XUiHelper")
    if not (helper and type(helper.CalcTextWidth) == "function") then
        return false
    end
    if helper.CalcTextWidth ~= state.wrappedCalcTextWidth then
        state.origCalcTextWidth = helper.CalcTextWidth
        state.wrappedCalcTextWidth = function(textObj, ...)
            return state.calcTextWidthImpl(textObj, ...)
        end
        helper.CalcTextWidth = state.wrappedCalcTextWidth
    end
    return true
end

state.initDependencyImpl = function(...)
    local res = table.pack(state.origInitDependency(...))
    wrapNoticeManager()
    wrapCalcTextWidth()
    for _, key in ipairs(state.initHookOrder) do
        local fn = state.initHooks[key]
        if type(fn) == "function" then
            local ok, err = xpcall(fn, debug.traceback)
            if not ok then XLog.Error("AscNet InitDependency hook '" .. tostring(key) .. "': " .. tostring(err)) end
        end
    end
    return table.unpack(res, 1, res.n)
end

local function wrapInitDependency()
    local data = rawget(_G, "XDataCenter")
    if not (data and type(data.InitDependency) == "function") then
        return false
    end
    if data.InitDependency ~= state.wrappedInitDependency then
        state.origInitDependency = data.InitDependency
        state.wrappedInitDependency = function(...)
            return state.initDependencyImpl(...)
        end
        data.InitDependency = state.wrappedInitDependency
    end
    return true
end

local function install()
    wrapInitDependency()
    wrapNoticeManager()
    wrapCalcTextWidth()
    if state.wrapped then return true end
    local functions = rawget(_G, "XFunctionManager")
    local configs = rawget(_G, "XUiConfigs")
    if not (functions and type(functions.SkipInterface) == "function"
        and configs and type(configs.GetSystemSubMenuList) == "function") then
        XLog.Error("AscNet second menu: XFunctionManager/XUiConfigs not loaded; no second-menu entries")
        return false
    end
    if functions.SkipInterface ~= state.wrappedSkip then
        state.origSkip = functions.SkipInterface
        state.wrappedSkip = function(id, ...)
            return state.skipImpl(id, ...)
        end
        functions.SkipInterface = state.wrappedSkip
    end
    if configs.GetSystemSubMenuList ~= state.wrappedSystemList then
        state.origSystemList = configs.GetSystemSubMenuList
        state.wrappedSystemList = function(...)
            return state.systemListImpl(...)
        end
        configs.GetSystemSubMenuList = state.wrappedSystemList
    end
    state.wrapped = true
    return true
end

-- Backfill SubMenuType and attach 7.0 NoticeManager hooks when hot-reloaded over an older state.
do
    local sysType = systemSubMenuType()
    for _, key in ipairs(state.order) do
        local entry = state.entries[key]
        if entry and entry.row and entry.row.SubMenuType == nil then
            entry.row.SubMenuType = sysType
        end
    end
    if #state.order > 0 or state.wrapped then
        wrapInitDependency()
        wrapNoticeManager()
        wrapCalcTextWidth()
    end
end

function XAscNetSubMenu.Add(def)
    assert(type(def.key) == "string" and type(def.skipId) == "number" and type(def.open) == "function",
        "XAscNetSubMenu.Add needs key, skipId and open")
    local owner = state.bySkipId[def.skipId]
    assert(not owner or owner.key == def.key, "skip id " .. def.skipId .. " already used by " .. tostring(owner and owner.key))
    local old = state.entries[def.key]
    if old then state.bySkipId[old.skipId] = nil else table.insert(state.order, def.key) end
    -- Every XTableUiMainSubMenu column plus SubMenuType for 7.0 XUiGridMainSubMenu: consumers rely on the loader's
    -- row shape, where list columns are empty tables (XRedPointConditionSubMenuNewSystem iterates RedPointCondition).
    local entry = {
        key = def.key, skipId = def.skipId, open = def.open,
        row = {
            Id = def.skipId, TimeId = 0, Title = def.title, SubTitle = def.subtitle, Desc = def.subtitle, StyleType = 2,
            BtnIcon = def.icon, SkipId = def.skipId, ConditionId = 0, RedPointCondition = {}, RedPointParam = {},
            SubMenuType = systemSubMenuType(),
        },
    }
    state.entries[def.key] = entry
    state.bySkipId[def.skipId] = entry
    return install()
end

function XAscNetSubMenu.OnInitDependency(key, fn)
    assert(type(key) == "string" and type(fn) == "function", "XAscNetSubMenu.OnInitDependency needs key and fn")
    if state.initHooks[key] == nil then
        table.insert(state.initHookOrder, key)
    end
    state.initHooks[key] = fn
    return wrapInitDependency()
end

function XAscNetSubMenu.List()
    local list = {}
    for _, key in ipairs(state.order) do
        local entry = state.entries[key]
        if entry then
            table.insert(list, {key = entry.key, skipId = entry.skipId, title = entry.row.Title, open = entry.open})
        end
    end
    return list
end

return XAscNetSubMenu
