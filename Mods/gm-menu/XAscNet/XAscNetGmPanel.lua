-- Pure-Lua replacement for the stripped XDebugManager GM panel; the UGUI builder lives in core's XAscNetPanel.
local XAscNetPanel = require("XAscNet/XAscNetPanel")
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local I18n = require("XAscNet/XAscNetI18n")
local labels = require("XAscNet/XAscNetGmLabels")
local U = CS.UnityEngine
local watching = false
local bezelReady = U.Application.platform ~= U.RuntimePlatform.Android
local bezelFrames = 0
local init
local TEXT = {
    menu_title = {en = "GM Menu", ja = "GM メニュー", ko = "GM 메뉴", ["zh-CN"] = "GM 菜单", ["zh-TW"] = "GM 選單"},
    ascnet_sub = {en = "AscNet", ja = "AscNet", ko = "AscNet", ["zh-CN"] = "AscNet", ["zh-TW"] = "AscNet"},
    module_input = {
        en = "Lua module (e.g. XUi/XUiLogin/XUiLogin)",
        ja = "Lua モジュール (例: XUi/XUiLogin/XUiLogin)",
        ko = "Lua 모듈 (예: XUi/XUiLogin/XUiLogin)",
        ["zh-CN"] = "Lua 模块 (例: XUi/XUiLogin/XUiLogin)",
        ["zh-TW"] = "Lua 模組 (例: XUi/XUiLogin/XUiLogin)",
    },
    hot_reload = {
        en = "Hot reload module",
        ja = "モジュールをホットリロード",
        ko = "모듈 핫 리로드",
        ["zh-CN"] = "热重载模块",
        ["zh-TW"] = "熱重載模組",
    },
    no_reloader = {
        en = "XHotReload is not loaded (needs remote-config Debug)",
        ja = "XHotReload が読み込まれていません（リモート設定の Debug が必要です）",
        ko = "XHotReload가 로드되지 않았습니다 (원격 설정 Debug 필요)",
        ["zh-CN"] = "未加载 XHotReload（需要远程配置开启 Debug）",
        ["zh-TW"] = "未載入 XHotReload（需要遠端設定開啟 Debug）",
    },
    not_loaded = {
        en = "not loaded yet, nothing to reload: %s",
        ja = "まだ読み込まれていないためリロードできません: %s",
        ko = "아직 로드되지 않아 다시 로드할 수 없습니다: %s",
        ["zh-CN"] = "尚未加载，无法重载：%s",
        ["zh-TW"] = "尚未載入，無法重載：%s",
    },
    reloaded = {en = "Reloaded %s", ja = "%s をリロードしました", ko = "%s 다시 로드됨", ["zh-CN"] = "已重载 %s", ["zh-TW"] = "已重載 %s"},
}
local function tr(key, ...)
    return I18n.Translator(TEXT)(key, ...)
end
-- An exact label first; otherwise the known pieces of it, for text the game builds at run time.
local function translate(value)
    if type(value) ~= "string" then return value end
    local exact = labels[value]
    if exact then return exact end
    for _, row in ipairs(labels._fragments or {}) do
        if value:find(row[1], 1, true) then
            value = (value:gsub((row[1]:gsub("%p", "%%%0")), (row[2]:gsub("%%", "%%%%"))))
        end
    end
    return value
end
-- The game's messages and dialogs, translated the same way. XGmTestManager uses this in place of XUiManager.
local uiManager = setmetatable({}, {__index = function(_, key) return rawget(_G, "XUiManager")[key] end})
for _, name in ipairs({"TipMsg", "TipMsgEnqueue", "SystemDialogTip", "UiFubenDialogTip"}) do
    uiManager[name] = function(...)
        local args = table.pack(...)
        for index = 1, args.n do
            if type(args[index]) == "string" then args[index] = translate(args[index]) end
        end
        return rawget(_G, "XUiManager")[name](table.unpack(args, 1, args.n))
    end
end
local Panel
local function addModBoxes()
    if not (Panel.AddBoxRow and XAscNetSubMenu.List) then return end
    local items = {}
    for _, entry in ipairs(XAscNetSubMenu.List()) do
        if entry.key ~= "gm-menu" and entry.open then
            table.insert(items, {
                label = entry.title,
                onClick = function() Panel.Close(); entry.open() end,
            })
        end
    end
    if #items > 0 then Panel:AddBoxRow(items) end
end
Panel = XAscNetPanel.New{
    name = "AscNetGmMenu", title = tr("menu_title"), tag = "[GM menu]", translate = translate,
    edgeLabel = "GM", edge = "right",
    translateRefreshed = function(value)
        for _, prefix in ipairs({"当前服务器", "已启动时间", "用户名", "客户端版本", "原版本", "现版本", "未登录"}) do
            value = value:gsub(prefix, function() return translate(prefix) end)
        end
        return translate(value)
    end,
    init = function()
        Panel.Safe(addModBoxes)
        Panel.Safe(init)
        Panel.Safe(Panel.AddAscNetMenu)
    end,
}
Panel.UiManager = uiManager
-- AscNet tools next to the game's own menus. Hot reload uses the game's XHotReload (XHotReload.lua:110), which
-- needs remote-config Debug and re-reads the module through the external loader; UI modules apply on next open.
function Panel.AddAscNetMenu()
    local module = "XUi/XUiLogin/XUiLogin"
    Panel:AddSubMenu(tr("ascnet_sub"), function()
        Panel:AddInput(tr("module_input"), function(value) module = value end)
        Panel:AddButton(tr("hot_reload"), function()
            local reloader = rawget(_G, "XHotReload")
            if not (reloader and reloader.Reload) then error(tr("no_reloader")) end
            if not package.loaded[module] then error(tr("not_loaded", tostring(module))) end
            reloader.Reload(module)
            XUiManager.TipMsg(tr("reloaded", module))
        end)
    end)
end
function Panel.StartWatcher(callback)
    if watching then return end
    init = callback
    local ok, err = pcall(XAscNetSubMenu.Add, {
        key = "gm-menu", skipId = 990001, title = tr("menu_title"), subtitle = "AscNet",
        icon = "Assets/Product/Texture/Atlas/UiMain/UiMainIconLogoStrategy.png", open = Panel.Open,
    })
    if not ok then XLog.Error("AscNet GM menu: no second-menu button: " .. tostring(err)) end
    local scheduler = rawget(_G, "XScheduleManager")
    -- Runs while the game is still requiring its managers: never throw here, or the boot require fails.
    if not (scheduler and scheduler.ScheduleForever) then
        XLog.Error("AscNet GM menu: XScheduleManager is not loaded; Ctrl+Shift+D is unavailable")
        return
    end
    watching = true
    local function poll()
        if not bezelReady then
            if Panel.IsOpen() then
                bezelReady = true
            else
                bezelFrames = bezelFrames + 1
                if bezelFrames >= 60 then
                    bezelFrames = 0
                    bezelReady = Panel.ShowHandle()
                end
            end
        end
        local input, key = U.Input, U.KeyCode
        if input.GetKeyDown(key.D) and (input.GetKey(key.LeftControl) or input.GetKey(key.RightControl))
            and (input.GetKey(key.LeftShift) or input.GetKey(key.RightShift)) then Panel.Toggle() end
    end
    local function arm()
        scheduler.ScheduleForever(function() Panel.Safe(poll) end, 0)
    end
    -- Boot and every return to login clear timers, including this early registration.
    local private = require("XCommon/XScheduleManager")
    local clear = private.__Clear__
    private.__Clear__ = function(...)
        clear(...)
        Panel.Safe(arm)
    end
    arm()
end
return Panel
