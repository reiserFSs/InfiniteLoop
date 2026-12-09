-- Main-screen second-menu "Mod List": lists the installed client mods from the generated catalog and hot-reloads a
-- mod's Lua modules. Loaded at boot by core's XLoginManager hook: top level only registers the entry.
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local XAscNetPanel = require("XAscNet/XAscNetPanel")
local I18n = require("XAscNet/XAscNetI18n")
local ModList = {}
-- Hot reload re-runs this chunk: keep one panel (and window) alive across it.
local state = rawget(_G, "XAscNetModListState")
if not state then
    state = {}
    rawset(_G, "XAscNetModListState", state)
end

local TEXT = {
    title = {en = "Mod List", ja = "Mod 一覧", ko = "모드 목록", ["zh-CN"] = "Mod 列表", ["zh-TW"] = "Mod 列表"},
    missing_catalog = {
        en = "The mod catalog (XAscNet/XAscNetModCatalog) is missing: reinstall the client mods.",
        ja = "Mod カタログ (XAscNet/XAscNetModCatalog) が見つかりません。クライアント Mod を再インストールしてください。",
        ko = "모드 카탈로그(XAscNet/XAscNetModCatalog)가 없습니다. 클라이언트 모드를 다시 설치하세요.",
        ["zh-CN"] = "缺少 Mod 目录 (XAscNet/XAscNetModCatalog)：请重新安装客户端 Mod。",
        ["zh-TW"] = "缺少 Mod 目錄 (XAscNet/XAscNetModCatalog)：請重新安裝用戶端 Mod。",
    },
    empty = {
        en = "No client mods are installed.",
        ja = "インストールされているクライアント Mod はありません。",
        ko = "설치된 클라이언트 모드가 없습니다.",
        ["zh-CN"] = "未安装任何客户端 Mod。",
        ["zh-TW"] = "未安裝任何用戶端 Mod。",
    },
    no_reload = {
        en = "XHotReload is not loaded (needs remote-config Debug)",
        ja = "XHotReload が読み込まれていません（リモート設定の Debug が必要です）",
        ko = "XHotReload가 로드되지 않았습니다 (원격 설정 Debug 필요)",
        ["zh-CN"] = "未加载 XHotReload（需要远程配置开启 Debug）",
        ["zh-TW"] = "未載入 XHotReload（需要遠端設定開啟 Debug）",
    },
    reload = {en = "Reload %s", ja = "%s をリロード", ko = "%s 다시 로드", ["zh-CN"] = "重载 %s", ["zh-TW"] = "重載 %s"},
    open = {en = "Open %s", ja = "%s を開く", ko = "%s 열기", ["zh-CN"] = "打开 %s", ["zh-TW"] = "開啟 %s"},
    reloaded = {
        en = "Reloaded %s of %s",
        ja = "%s をリロードしました（対象: %s）",
        ko = "%s 다시 로드됨 (%s)",
        ["zh-CN"] = "已重载 %s（%s）",
        ["zh-TW"] = "已重載 %s（%s）",
    },
    not_loaded = {
        en = " (%d not loaded yet)",
        ja = "（未読み込み %d 件）",
        ko = " (%d개 미로드)",
        ["zh-CN"] = "（%d 个尚未加载）",
        ["zh-TW"] = "（%d 個尚未載入）",
    },
    module_s = {en = "module", ja = "モジュール", ko = "모듈", ["zh-CN"] = "模块", ["zh-TW"] = "模組"},
    module_p = {en = "modules", ja = "モジュール", ko = "모듈", ["zh-CN"] = "模块", ["zh-TW"] = "模組"},
    table_s = {en = "table", ja = "テーブル", ko = "테이블", ["zh-CN"] = "配置表", ["zh-TW"] = "配置表"},
    table_p = {en = "tables", ja = "テーブル", ko = "테이블", ["zh-CN"] = "配置表", ["zh-TW"] = "配置表"},
}

local function tr(key, ...)
    return I18n.Translator(TEXT)(key, ...)
end

local function plural(count, singularKey, pluralKey)
    if I18n.Language() == "en" then
        return count .. " " .. tr(count == 1 and singularKey or pluralKey)
    end
    return count .. " " .. tr(singularKey)
end

function ModList.Reload(panel, mod)
    local reloader = rawget(_G, "XHotReload")
    if not (reloader and reloader.Reload) then
        panel.SetStatus(tr("no_reload"), true)
        return
    end
    local reloaded, skipped, errors = 0, 0, {}
    for _, module in ipairs(mod.modules) do
        if package.loaded[module] == nil then
            skipped = skipped + 1
        else
            local ok, err = pcall(reloader.Reload, module)
            if ok then reloaded = reloaded + 1 else table.insert(errors, module .. ": " .. tostring(err)) end
        end
    end
    local message = tr("reloaded", plural(reloaded, "module_s", "module_p"), mod.name)
    if skipped > 0 then message = message .. tr("not_loaded", skipped) end
    if #errors > 0 then message = message .. "\n" .. table.concat(errors, "\n") end
    panel.SetStatus(message, #errors > 0)
    XUiManager.TipMsg(message)
end

function ModList.Build(panel)
    local ok, catalog = pcall(require, "XAscNet/XAscNetModCatalog")
    if not (ok and type(catalog) == "table") then
        panel:AddText(tr("missing_catalog") .. "\n" .. (ok and "" or tostring(catalog)), nil, 160)
        return
    end
    if #catalog == 0 then
        panel:AddText(tr("empty"))
        return
    end
    for _, entry in ipairs(XAscNetSubMenu.List()) do
        if entry.key ~= "mod-list" and type(entry.open) == "function" then
            panel:AddButton(tr("open", entry.title or entry.key), function()
                panel.Close()
                entry.open()
            end)
        end
    end
    for _, mod in ipairs(catalog) do
        local modules = mod.modules or {}
        local head = mod.name .. (mod.core and "  [core]" or "") .. "  -  " .. plural(#modules, "module_s", "module_p")
            .. ", " .. plural(#(mod.tables or {}), "table_s", "table_p")
        panel:AddText(head .. "\n" .. tostring(mod.description or "") .. "\n" .. table.concat(modules, ", "), nil, 150, 21)
        -- Reloading a module under XManager/ makes XHotReload re-run that manager's Init(); core's boot hook lives in
        -- the game's XLoginManager, which must not be re-initialised mid-session.
        if #modules > 0 and not mod.core then
            panel:AddButton(tr("reload", mod.name), function() ModList.Reload(panel, {name = mod.name, modules = modules}) end)
        end
    end
end

function ModList.Open()
    if not state.panel then
        state.panel = XAscNetPanel.New{
            name = "AscNetModList", title = tr("title"), tag = "[Mod list]", rebuild = true, edge = "left",
            init = function(panel) return ModList.Build(panel) end,
        }
    end
    state.panel.Open()
end

local ok, err = pcall(XAscNetSubMenu.Add, {
    key = "mod-list", skipId = 990002, title = tr("title"), subtitle = "AscNet",
    icon = "Assets/Product/Texture/Atlas/UiMain/UiMainIconLogoCartoon.png",
    open = function() ModList.Open() end,
})
if not ok then XLog.Error("AscNet Mod List entry failed: " .. tostring(err)) end

-- Other mods start themselves with a module named XAscNet/<Name>Boot (second-menu entry, hotkey): require every
-- installed one now, while the game is still requiring its managers. A broken one is logged and skipped.
local cataloged, catalog = pcall(require, "XAscNet/XAscNetModCatalog")
for _, mod in ipairs(cataloged and type(catalog) == "table" and catalog or {}) do
    for _, module in ipairs(mod.modules or {}) do
        if module:match("^XAscNet/.+Boot$") then
            local loaded, failure = pcall(require, module)
            if not loaded then XLog.Error("AscNet boot module " .. module .. " failed: " .. tostring(failure)) end
        end
    end
end
return ModList
