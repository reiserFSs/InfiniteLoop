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
local OVERLAY_VERSION = 2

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
        chatSeenOpen = false,
        chatOpenedFrame = 0,
        chatClosedFrame = 0,
        focusChatInput = false,
        cameraDisabled = false,
        fightUiHidden = false,
        inputSwitched = false,
        overlayVersion = 0,
    }
    rawset(_G, "XAscNetBabyloniaBootState", state)
end

local function isUnityNil(obj)
    if obj == nil then return true end
    if XTool and XTool.UObjIsNil then
        local ok, res = pcall(XTool.UObjIsNil, obj)
        if ok then return res end
    end
    local ok, eq = pcall(function() return obj:Equals(nil) end)
    return (not ok) or eq
end

local function isInputFocused()
    local ok, focused = pcall(function()
        local es = EventSystems and EventSystems.EventSystem and EventSystems.EventSystem.current
        if isUnityNil(es) then return false end
        local sel = es.currentSelectedGameObject
        if isUnityNil(sel) then return false end
        if not isUnityNil(sel:GetComponent(typeof(UI.InputField))) then return true end
        local okTmp, tmpType = pcall(function() return typeof(CS.TMPro.TMP_InputField) end)
        if okTmp and tmpType and not isUnityNil(sel:GetComponent(tmpType)) then return true end
        return false
    end)
    return ok and focused or false
end

local function getDefaultFont()
    if not isUnityNil(state.font) then return state.font end
    -- Grab the game's active UI font (same approach as XAscNetPanel); built-in fonts are stripped in IL2CPP builds.
    local okFind, found = pcall(function()
        local texts = U.Resources.FindObjectsOfTypeAll(typeof(UI.Text))
        if texts then
            for i = 0, texts.Length - 1 do
                local f = texts[i].font
                if not isUnityNil(f) then return f end
            end
        end
        return nil
    end)
    if okFind and not isUnityNil(found) then
        state.font = found
        return found
    end
    local ok, font = pcall(function() return U.Resources.GetBuiltinResource(typeof(U.Font), "LegacyRuntime.ttf") end)
    if not ok or isUnityNil(font) then
        ok, font = pcall(function() return U.Resources.GetBuiltinResource(typeof(U.Font), "Arial.ttf") end)
    end
    if ok and not isUnityNil(font) then
        state.font = font
        return font
    end
    return nil
end

local function newUiObject(name, parent)
    local go = U.GameObject(name)
    local rt = go:AddComponent(typeof(U.RectTransform))
    if parent then rt:SetParent(parent, false) end
    return go, rt
end

local function restoreBigWorldControls()
    if state.cameraDisabled then
        state.cameraDisabled = false
        pcall(function()
            if XFightUtil and XFightUtil.SetCameraOpEnabled then
                XFightUtil.SetCameraOpEnabled(true)
            end
        end)
    end
    if state.fightUiHidden then
        state.fightUiHidden = false
        pcall(function()
            if XMVCA and XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldGamePlay.SetFightUiActive then
                XMVCA.XBigWorldGamePlay:SetFightUiActive(true)
            end
        end)
    end
    if state.inputSwitched then
        state.inputSwitched = false
        pcall(function()
            if XMVCA and XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldGamePlay.ChangeFightInput then
                XMVCA.XBigWorldGamePlay:ChangeFightInput()
            elseif CS.StatusSyncFight and CS.StatusSyncFight.XFightClient then
                CS.StatusSyncFight.XFightClient.SetControlCameraByDrag(false)
            end
        end)
    end
end

local function openBabyloniaChat()
    if not XLuaUiManager then return end
    if state.chatOpenedByMod
        or XLuaUiManager.IsUiShow("UiChatServeMain")
        or (XLuaUiManager.IsUiPushing and XLuaUiManager.IsUiPushing("UiChatServeMain")) then
        return
    end
    if not state.inputSwitched then
        local ok, applied = pcall(function()
            if XMVCA and XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldGamePlay.ChangeSystemInput then
                XMVCA.XBigWorldGamePlay:ChangeSystemInput()
                return true
            elseif CS.StatusSyncFight and CS.StatusSyncFight.XFightClient then
                CS.StatusSyncFight.XFightClient.SetControlCameraByDrag(true)
                return true
            end
            return false
        end)
        if ok and applied then state.inputSwitched = true end
    end
    if not state.cameraDisabled then
        local ok, applied = pcall(function()
            if XFightUtil and XFightUtil.SetCameraOpEnabled then
                XFightUtil.SetCameraOpEnabled(false)
                return true
            end
            return false
        end)
        if ok and applied then state.cameraDisabled = true end
    end
    if not state.fightUiHidden then
        local ok, applied = pcall(function()
            if XMVCA and XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldGamePlay.SetFightUiActive then
                XMVCA.XBigWorldGamePlay:SetFightUiActive(false)
                return true
            end
            return false
        end)
        if ok and applied then state.fightUiHidden = true end
    end
    pcall(function()
        U.Cursor.visible = true
        U.Cursor.lockState = U.CursorLockMode.None
    end)
    state.chatOpenedByMod = true
    state.chatSeenOpen = false
    state.chatOpenedFrame = U.Time.frameCount
    state.focusChatInput = true
    local roomType = (ChatChannelType and ChatChannelType.Room) or 4
    local worldType = (ChatChannelType and ChatChannelType.World) or 2
    if XUiHelper and XUiHelper.OpenUiChatServeMain then
        XUiHelper.OpenUiChatServeMain(false, roomType, worldType)
    else
        XLuaUiManager.Open("UiChatServeMain", false, roomType, worldType)
    end
end

local function handleOpenChatKeys()
    local topUi = XLuaUiManager.GetTopUiName and XLuaUiManager.GetTopUiName() or ""
    if topUi ~= "UiChatServeMain" then
        return
    end
    local xui = XLuaUiManager.FindTopUi and XLuaUiManager.FindTopUi("UiChatServeMain")
    local proxy = xui and not isUnityNil(xui.UiProxy) and xui.UiProxy or nil
    local luaUi = proxy and proxy.UiLuaTable or nil
    if state.focusChatInput and luaUi and not isUnityNil(luaUi.InputField) then
        state.focusChatInput = false
        if luaUi.InputField.interactable then
            pcall(function()
                luaUi.InputField:ActivateInputField()
                luaUi.InputField:Select()
            end)
        end
    end
    if U.Time.frameCount <= (state.chatOpenedFrame or 0) then
        return
    end
    local input, key = U.Input, U.KeyCode
    if input.GetKeyDown(key.Escape) then
        pcall(XLuaUiManager.Close, "UiChatServeMain")
        return
    end
    if input.GetKeyDown(key.Return) or input.GetKeyDown(key.KeypadEnter) then
        if luaUi and not isUnityNil(luaUi.InputField) and luaUi.InputField.interactable then
            local canSend = isUnityNil(luaUi.BtnSend) or luaUi.BtnSend.interactable
            local text = luaUi.InputField.text
            if canSend and type(text) == "string" and text:match("%S") then
                if luaUi.OnBtnSendClick then
                    pcall(luaUi.OnBtnSendClick, luaUi)
                elseif not isUnityNil(luaUi.BtnSend) then
                    pcall(function() luaUi.BtnSend.onClick:Invoke() end)
                end
            end
            if luaUi.InputField.interactable then
                pcall(function()
                    luaUi.InputField:ActivateInputField()
                end)
            end
        end
    end
end

local function ensureOverlay()
    if state.overlayVersion == OVERLAY_VERSION and not isUnityNil(state.canvasGo) then
        return state.canvasGo
    end
    if not isUnityNil(state.canvasGo) then
        pcall(U.Object.Destroy, state.canvasGo)
    end
    state.canvasGo = nil
    state.chatBtnGo = nil
    state.labels = {}

    local go, rootRt = newUiObject("AscNetBabyloniaOverlay")
    U.Object.DontDestroyOnLoad(go)
    local canvas = go:AddComponent(typeof(U.Canvas))
    canvas.renderMode = U.RenderMode.ScreenSpaceOverlay
    -- Above PGR's HUD canvases (which use sortingOrder 1000+), below XAscNetPanel (32760).
    canvas.sortingOrder = 25000
    local scaler = go:AddComponent(typeof(UI.CanvasScaler))
    scaler.uiScaleMode = UI.CanvasScaler.ScaleMode.ScaleWithScreenSize
    scaler.referenceResolution = U.Vector2(1920, 1080)
    scaler.matchWidthOrHeight = 0.5
    go:AddComponent(typeof(UI.GraphicRaycaster))

    -- Unobtrusive bottom-left Chat button (Enter hotkey).
    local btnGo, rt = newUiObject("ChatButton", rootRt)
    rt.anchorMin = U.Vector2(0, 0)
    rt.anchorMax = U.Vector2(0, 0)
    rt.pivot = U.Vector2(0, 0)
    rt.anchoredPosition = U.Vector2(28, 28)
    rt.sizeDelta = U.Vector2(156, 40)
    local bg = btnGo:AddComponent(typeof(UI.Image))
    bg.color = U.Color(0.06, 0.08, 0.12, 0.78)
    local btn = btnGo:AddComponent(typeof(UI.Button))
    btn.targetGraphic = bg
    btn.onClick:AddListener(function()
        local ok, err = xpcall(openBabyloniaChat, debug.traceback)
        if not ok then XLog.Error("Babylonia Social chat button: " .. tostring(err)) end
    end)

    local txtGo, trt = newUiObject("Label", rt)
    trt.anchorMin = U.Vector2(0, 0)
    trt.anchorMax = U.Vector2(1, 1)
    trt.offsetMin = U.Vector2(8, 0)
    trt.offsetMax = U.Vector2(-8, 0)
    local txt = txtGo:AddComponent(typeof(UI.Text))
    local font = getDefaultFont()
    if font then txt.font = font end
    txt.fontSize = 19
    txt.alignment = U.TextAnchor.MiddleCenter
    txt.color = U.Color(0.92, 0.95, 1.0, 0.96)
    txt.raycastTarget = false
    txt.text = "Chat [Enter]"

    state.canvasGo = go
    state.chatBtnGo = btnGo
    state.overlayVersion = OVERLAY_VERSION
    return go
end

local function acquireLabel(index)
    local entry = state.labels[index]
    if entry and not isUnityNil(entry.go) then
        return entry
    end
    local root = ensureOverlay()
    local go, rt = newUiObject("PeerName_" .. tostring(index), root.transform)
    rt.anchorMin = U.Vector2(0, 0)
    rt.anchorMax = U.Vector2(0, 0)
    rt.pivot = U.Vector2(0.5, 0.5)
    rt.sizeDelta = U.Vector2(260, 28)
    local bg = go:AddComponent(typeof(UI.Image))
    bg.color = U.Color(0.05, 0.07, 0.11, 0.62)
    bg.raycastTarget = false

    local txtGo, trt = newUiObject("Text", rt)
    trt.anchorMin = U.Vector2(0, 0)
    trt.anchorMax = U.Vector2(1, 1)
    trt.offsetMin = U.Vector2(6, 0)
    trt.offsetMax = U.Vector2(-6, 0)
    local txt = txtGo:AddComponent(typeof(UI.Text))
    local font = getDefaultFont()
    if font then txt.font = font end
    txt.fontSize = 17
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

local function isFreeRoamTopUi(topUi)
    if topUi == "" or topUi == "UiFightDLC" or topUi == "UiBigWorldHud" then
        return true
    end
    if topUi:find("Drama", 1, true) then
        return false
    end
    return topUi:sub(1, 10) == "UiFightDlc"
        or topUi:sub(1, 10) == "UiFightDLC"
        or (topUi:sub(1, 7) == "UiFight" and topUi:sub(-3) == "DLC")
        or topUi:sub(1, 15) == "UiBigWorldFight"
end

local function poll()
    local fight = CS.StatusSyncFight and CS.StatusSyncFight.XFightClient and CS.StatusSyncFight.XFightClient.FightInstance
    local level = fight and fight.CurrentLevel
    local levelId = level and level.LevelId or 0
    local inHub = level ~= nil and HUB_LEVELS[levelId] == true
    local hudShown = XLuaUiManager and XLuaUiManager.IsUiShow("UiBigWorldHud")
    local chatOpen = XLuaUiManager and XLuaUiManager.IsUiShow("UiChatServeMain")

    if state.chatOpenedByMod then
        local stillLoading = (not state.chatSeenOpen) and inHub
            and (U.Time.frameCount - (state.chatOpenedFrame or 0)) < 120
        if (chatOpen and inHub) or stillLoading then
            if chatOpen then
                state.chatSeenOpen = true
            end
            if not isUnityNil(state.canvasGo) and state.canvasGo.activeSelf then
                hideAllLabels()
                state.canvasGo:SetActive(false)
            end
            pcall(function()
                U.Cursor.visible = true
                U.Cursor.lockState = U.CursorLockMode.None
            end)
            if chatOpen then
                handleOpenChatKeys()
            end
            return
        end
        state.chatOpenedByMod = false
        state.chatSeenOpen = false
        state.focusChatInput = false
        state.chatClosedFrame = U.Time.frameCount
        restoreBigWorldControls()
    end

    if not inHub or not hudShown then
        if not isUnityNil(state.canvasGo) and state.canvasGo.activeSelf then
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
    local topUi = XLuaUiManager.GetTopUiName and XLuaUiManager.GetTopUiName() or ""
    local stackTop = XLuaUiManager.GetUIStackTopUiName and XLuaUiManager.GetUIStackTopUiName() or ""
    local canInteract = (not chatOpen)
        and (stackTop == "" or stackTop == "UiFightDLC" or stackTop == "UiBigWorldHud")
        and isFreeRoamTopUi(topUi)

    overlay:SetActive(true)
    if not isUnityNil(state.chatBtnGo) then
        state.chatBtnGo:SetActive(canInteract)
    end

    if canInteract and U.Time.frameCount > (state.chatClosedFrame or 0) and not isInputFocused() then
        local input, key = U.Input, U.KeyCode
        if input.GetKeyDown(key.Return) or input.GetKeyDown(key.KeypadEnter) then
            openBabyloniaChat()
            return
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
