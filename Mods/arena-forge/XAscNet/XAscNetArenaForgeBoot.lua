-- Arena Forge boot: required by core's XAscNetModList at game start (every installed XAscNet/*Boot module is).
-- Registers the main screen's second-menu entry and the Ctrl+Shift+F hotkey; the UI loads on first use. Never throws.
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local U = CS.UnityEngine
local Boot = {}

-- Hot reload re-runs this chunk: keep one hotkey GameObject and replace its update callback.
local state = rawget(_G, "XAscNetArenaForgeBootState")
if not state then
    state = {}
    rawset(_G, "XAscNetArenaForgeBootState", state)
end

local function forge() return require("XAscNet/XAscNetArenaForge") end

local function poll()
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
    local ok, err = pcall(XAscNetSubMenu.Add, {
        key = "ascnet-arena-forge",
        skipId = 990004,
        title = "Arena Forge",
        subtitle = "Custom Boss Rush",
        icon = "Assets/Product/Texture/Atlas/UiMain/UiMainIconLogoCartoon.png",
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
