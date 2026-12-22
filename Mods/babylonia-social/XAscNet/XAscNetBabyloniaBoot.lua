-- Babylonia Social boot: required by core's XAscNetModList at game start (every installed XAscNet/*Boot module is).
-- In Babylonia public hubs (4001/5001/6001): adds an unobtrusive Chat button + Enter hotkey that opens native
-- UiChatServeMain (Room = Babylonia hub chat, plus World/Guild/DM tabs), and draws floating overhead nameplates
-- above replicated P2P remote players. Never throws.
local U = CS.UnityEngine
local UI = CS.UnityEngine.UI
local EventSystems = CS.UnityEngine.EventSystems

local HUB_LEVELS = { [4001] = true, [5001] = true, [6001] = true }
local SYNTHETIC_UID_MIN = 0x40000000
local SYNTHETIC_UID_MAX = 0x7FFFFFFF
local MAX_NAMEPLATE_DIST = 45.0
local SCAN_INTERVAL = 0.5
local NAME_RETRY_INTERVAL = 10.0

local Boot = {}
local state = rawget(_G, "XAscNetBabyloniaBootState")
if not state then
    state = {
        names = {},
        pending = {},
        labels = {},
        tracked = {},
        lastScan = 0,
        lastHubLevel = 0,
        chatOpenedByMod = false,
    }
    rawset(_G, "XAscNetBabyloniaBootState", state)
end

local function isInputFocused()
    local es = EventSystems and EventSystems.EventSystem and EventSystems.EventSystem.current
    if not es then return false end
    local sel = es.currentSelectedGameObject
    if not sel then return false end
    if sel:GetComponent(typeof(UI.InputField)) ~= nil then return true end
    local okTmp, tmpType = pcall(function() return typeof(CS.TMPro.TMP_InputField) end)
    if okTmp and tmpType and sel:GetComponent(tmpType) ~= nil then return true end
    return false
end

local function getDefaultFont()
    if state.font then return state.font end
    local ok, font = pcall(function() return U.Resources.GetBuiltinResource(typeof(U.Font), "LegacyRuntime.ttf") end)
    if not ok or not font then
        ok, font = pcall(function() return U.Resources.GetBuiltinResource(typeof(U.Font), "Arial.ttf") end)
    end
    state.font = font
    return font
end

local function openBabyloniaChat()
    if not XLuaUiManager then return end
    if XLuaUiManager.IsUiShow("UiChatServeMain") then return end
    pcall(function()
        if CS.StatusSyncFight and CS.StatusSyncFight.XFightClient then
            CS.StatusSyncFight.XFightClient.SetControlCameraByDrag(false)
        end
    end)
    pcall(function()
        U.Cursor.visible = true
        U.Cursor.lockState = U.CursorLockMode.None
    end)
    state.chatOpenedByMod = true
    local roomType = (ChatChannelType and ChatChannelType.Room) or 4
    local worldType = (ChatChannelType and ChatChannelType.World) or 2
    if XUiHelper and XUiHelper.OpenUiChatServeMain then
        XUiHelper.OpenUiChatServeMain(false, roomType, worldType)
    else
        XLuaUiManager.Open("UiChatServeMain", false, roomType, worldType)
    end
end

local function ensureOverlay()
    if state.canvasGo and pcall(function() return state.canvasGo.activeSelf end) then
        return state.canvasGo
    end
    local go = U.GameObject("AscNetBabyloniaOverlay")
    U.Object.DontDestroyOnLoad(go)
    local canvas = go:AddComponent(typeof(U.Canvas))
    canvas.renderMode = U.RenderMode.ScreenSpaceOverlay
    canvas.sortingOrder = 50
    local scaler = go:AddComponent(typeof(UI.CanvasScaler))
    scaler.uiScaleMode = UI.CanvasScaler.ScaleMode.ScaleWithScreenSize
    scaler.referenceResolution = U.Vector2(1920, 1080)
    go:AddComponent(typeof(UI.GraphicRaycaster))

    -- Unobtrusive bottom-left Chat button (Enter hotkey).
    local btnGo = U.GameObject("ChatButton")
    btnGo.transform:SetParent(go.transform, false)
    local rt = btnGo:AddComponent(typeof(U.RectTransform))
    rt.anchorMin = U.Vector2(0, 0)
    rt.anchorMax = U.Vector2(0, 0)
    rt.pivot = U.Vector2(0, 0)
    rt.anchoredPosition = U.Vector2(28, 24)
    rt.sizeDelta = U.Vector2(148, 36)
    local bg = btnGo:AddComponent(typeof(UI.Image))
    bg.color = U.Color(0.06, 0.08, 0.12, 0.72)
    local btn = btnGo:AddComponent(typeof(UI.Button))
    btn.targetGraphic = bg
    btn.onClick:AddListener(function()
        local ok, err = xpcall(openBabyloniaChat, debug.traceback)
        if not ok then XLog.Error("Babylonia Social chat button: " .. tostring(err)) end
    end)

    local txtGo = U.GameObject("Label")
    txtGo.transform:SetParent(btnGo.transform, false)
    local trt = txtGo:AddComponent(typeof(U.RectTransform))
    trt.anchorMin = U.Vector2(0, 0)
    trt.anchorMax = U.Vector2(1, 1)
    trt.offsetMin = U.Vector2(8, 0)
    trt.offsetMax = U.Vector2(-8, 0)
    local txt = txtGo:AddComponent(typeof(UI.Text))
    txt.font = getDefaultFont()
    txt.fontSize = 18
    txt.alignment = U.TextAnchor.MiddleCenter
    txt.color = U.Color(0.92, 0.95, 1.0, 0.95)
    txt.text = "Chat [Enter]"

    state.canvasGo = go
    state.chatBtnGo = btnGo
    state.labels = {}
    return go
end

local function acquireLabel(index)
    local entry = state.labels[index]
    if entry and pcall(function() return entry.go.activeSelf end) then
        return entry
    end
    local root = ensureOverlay()
    local go = U.GameObject("PeerName_" .. tostring(index))
    go.transform:SetParent(root.transform, false)
    local rt = go:AddComponent(typeof(U.RectTransform))
    rt.anchorMin = U.Vector2(0, 0)
    rt.anchorMax = U.Vector2(0, 0)
    rt.pivot = U.Vector2(0.5, 0.5)
    rt.sizeDelta = U.Vector2(260, 26)
    local bg = go:AddComponent(typeof(UI.Image))
    bg.color = U.Color(0.05, 0.07, 0.11, 0.58)
    bg.raycastTarget = false

    local txtGo = U.GameObject("Text")
    txtGo.transform:SetParent(go.transform, false)
    local trt = txtGo:AddComponent(typeof(U.RectTransform))
    trt.anchorMin = U.Vector2(0, 0)
    trt.anchorMax = U.Vector2(1, 1)
    trt.offsetMin = U.Vector2(6, 0)
    trt.offsetMax = U.Vector2(-6, 0)
    local txt = txtGo:AddComponent(typeof(UI.Text))
    txt.font = getDefaultFont()
    txt.fontSize = 16
    txt.alignment = U.TextAnchor.MiddleCenter
    txt.color = U.Color(1, 1, 1, 0.96)
    txt.raycastTarget = false
    txt.horizontalOverflow = U.HorizontalWrapMode.Overflow
    txt.verticalOverflow = U.VerticalWrapMode.Overflow

    entry = { go = go, rt = rt, txt = txt }
    state.labels[index] = entry
    return entry
end

local function hideAllLabels()
    for _, entry in ipairs(state.labels) do
        pcall(function() entry.go:SetActive(false) end)
    end
end

local function requestPeerName(uid)
    local now = U.Time.unscaledTime
    local lastReq = state.pending[uid]
    if lastReq and (now - lastReq) < NAME_RETRY_INTERVAL then
        return
    end
    state.pending[uid] = now
    if XNetwork and XNetwork.Call then
        pcall(function()
            XNetwork.Call("GetPlayerInfoListRequest", { Ids = { uid } }, function(res)
                if res and res.PlayerInfoList then
                    for _, info in ipairs(res.PlayerInfoList) do
                        if info and info.Id and info.Name and info.Name ~= "" then
                            state.names[info.Id] = info.Name
                        end
                    end
                end
            end)
        end)
    end
end

local function resolvePeerName(uid)
    local cached = state.names[uid]
    if cached and cached ~= "" then return cached end
    local ok, friendInfo = pcall(function()
        return XDataCenter and XDataCenter.SocialManager and XDataCenter.SocialManager.GetFriendInfo(uid)
    end)
    if ok and friendInfo and friendInfo.NickName and friendInfo.NickName ~= "" then
        state.names[uid] = friendInfo.NickName
        return friendInfo.NickName
    end
    requestPeerName(uid)
    return "Commandant"
end

local function extractPeerUid(actor)
    if actor.IsPlayer then return nil end
    -- Prefer SpawnerPlaceId (generated XLua wrap on StatusSyncFightXNpcWrap), falling back to Character.CreateTime.
    local okSp, sp = pcall(function() return actor.SpawnerPlaceId end)
    if okSp and type(sp) == "number" and sp >= SYNTHETIC_UID_MIN and sp <= SYNTHETIC_UID_MAX then
        return sp
    end
    local okCt, ct = pcall(function()
        local data = actor.NpcData
        return data and data.Character and data.Character.CreateTime
    end)
    if okCt and type(ct) == "number" and ct >= SYNTHETIC_UID_MIN and ct <= SYNTHETIC_UID_MAX then
        return ct
    end
    return nil
end

local function scanRemoteActors(level)
    local tracked = {}
    local ok, actors = pcall(function() return level:GetActorListCopy() end)
    if not ok or not actors then
        state.tracked = tracked
        return
    end
    local count = actors.Count or 0
    for i = 0, count - 1 do
        local actorRef = actors[i]
        if actorRef then
            local okRef, actor = pcall(function()
                if actorRef.IsValid then return actorRef.Actor end
                return nil
            end)
            if okRef and actor then
                local okUid, uid = pcall(extractPeerUid, actor)
                if okUid and uid then
                    tracked[#tracked + 1] = { actor = actor, uid = uid }
                    resolvePeerName(uid)
                end
            end
        end
    end
    state.tracked = tracked
end

local function resolveRenderPos(fight, actor)
    -- XNpc:GetTransform() is in Unity render space (floating-origin already applied).
    local okTr, tr = pcall(function() return actor:GetTransform() end)
    if okTr and tr then
        local okPos, pos = pcall(function() return tr.position end)
        if okPos and pos then return pos end
    end
    local okSim, simPos = pcall(function() return actor.Position end)
    if not okSim or not simPos then return nil end
    if fight and fight.RLManager then
        local okRp, rpos = pcall(function() return fight.RLManager:GetRenderPos(simPos) end)
        if okRp and rpos then return rpos end
    end
    return simPos
end

local function updateNameplates(fight)
    local cam = U.Camera.main
    if not cam then
        hideAllLabels()
        return
    end
    local camPos = cam.transform.position
    local screenW, screenH = U.Screen.width, U.Screen.height
    if screenW <= 0 or screenH <= 0 then
        hideAllLabels()
        return
    end
    local scaleX = 1920.0 / screenW
    local scaleY = 1080.0 / screenH
    local used = 0

    for _, item in ipairs(state.tracked) do
        local pos = resolveRenderPos(fight, item.actor)
        if pos then
            local dx = pos.x - camPos.x
            local dy = pos.y - camPos.y
            local dz = pos.z - camPos.z
            local distSq = dx * dx + dy * dy + dz * dz
            if distSq <= (MAX_NAMEPLATE_DIST * MAX_NAMEPLATE_DIST) then
                local headPos = U.Vector3(pos.x, pos.y + 2.05, pos.z)
                local sp = cam:WorldToScreenPoint(headPos)
                if sp.z > 0.2 and sp.x >= -100 and sp.x <= screenW + 100 and sp.y >= -50 and sp.y <= screenH + 50 then
                    used = used + 1
                    local lbl = acquireLabel(used)
                    lbl.txt.text = resolvePeerName(item.uid)
                    lbl.rt.anchoredPosition = U.Vector2(sp.x * scaleX, sp.y * scaleY)
                    lbl.go:SetActive(true)
                end
            end
        end
    end

    for i = used + 1, #state.labels do
        pcall(function() state.labels[i].go:SetActive(false) end)
    end
end

local function poll()
    local fight = CS.StatusSyncFight and CS.StatusSyncFight.XFightClient and CS.StatusSyncFight.XFightClient.FightInstance
    local level = fight and fight.CurrentLevel
    local levelId = level and level.LevelId or 0
    local inHub = level ~= nil and HUB_LEVELS[levelId] == true
    local hudShown = XLuaUiManager and XLuaUiManager.IsUiShow("UiBigWorldHud")

    if state.chatOpenedByMod and (not XLuaUiManager or not XLuaUiManager.IsUiShow("UiChatServeMain")) then
        state.chatOpenedByMod = false
        if inHub then
            pcall(function()
                if CS.StatusSyncFight and CS.StatusSyncFight.XFightClient then
                    CS.StatusSyncFight.XFightClient.SetControlCameraByDrag(true)
                end
            end)
        end
    end

    if not inHub or not hudShown then
        if state.canvasGo and pcall(function() return state.canvasGo.activeSelf end) and state.canvasGo.activeSelf then
            hideAllLabels()
            state.canvasGo:SetActive(false)
        end
        state.tracked = {}
        if not inHub then
            state.lastHubLevel = 0
        end
        return
    end

    if state.lastHubLevel ~= levelId then
        state.lastHubLevel = levelId
        pcall(function()
            if CS.StatusSyncFight and CS.StatusSyncFight.XFightConfig then
                CS.StatusSyncFight.XFightConfig.IsShowOtherPlayerName = true
            end
        end)
    end

    local overlay = ensureOverlay()
    local chatOpen = XLuaUiManager.IsUiShow("UiChatServeMain")
    local topUi = XLuaUiManager.GetTopUiName and XLuaUiManager.GetTopUiName() or ""
    local canInteract = (not chatOpen) and (topUi == "UiBigWorldHud" or topUi == "")

    overlay:SetActive(true)
    if state.chatBtnGo then
        state.chatBtnGo:SetActive(canInteract)
    end

    if canInteract and not isInputFocused() then
        local input, key = U.Input, U.KeyCode
        if input.GetKeyDown(key.Return) or input.GetKeyDown(key.KeypadEnter) then
            openBabyloniaChat()
        end
    end

    local now = U.Time.unscaledTime
    if (now - state.lastScan) >= SCAN_INTERVAL then
        state.lastScan = now
        scanRemoteActors(level)
    end

    if chatOpen then
        hideAllLabels()
    else
        updateNameplates(fight)
    end
end

local function guarded()
    local ok, err = xpcall(poll, debug.traceback)
    if not ok then XLog.Error("Babylonia Social update: " .. tostring(err)) end
end

local function install()
    if not (state.behaviour and pcall(function() return state.behaviour.enabled end)) then
        local go = U.GameObject("AscNetBabyloniaSocial")
        U.Object.DontDestroyOnLoad(go)
        state.behaviour = go:AddComponent(typeof(CS.XLuaBehaviour))
    end
    state.behaviour.LuaLateUpdate = guarded
end

local ok, err = pcall(install)
if not ok then XLog.Error("Babylonia Social boot failed: " .. tostring(err)) end
return Boot
