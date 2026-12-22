-- Babylonia Social boot: required by core's XAscNetModList at game start (every installed XAscNet/*Boot module is).
-- In Babylonia public hubs (4001/5001/6001): adds an unobtrusive Chat button + Enter hotkey that opens native
-- UiChatServeMain (Room = Babylonia hub chat, plus World/Guild/DM tabs), draws floating overhead nameplates and
-- NPC-style overhead chat bubbles (plain text only, omitting stickers/stamps), and syncs photo poses via native
-- XNpc.DoBehavior2ScriptEvent. Never throws.
local U = CS.UnityEngine
local UI = CS.UnityEngine.UI
local EventSystems = CS.UnityEngine.EventSystems

local HUB_LEVELS = { [4001] = true, [5001] = true, [6001] = true }
local SYNTHETIC_UID_MIN = 0x40000000
local SYNTHETIC_UID_MAX = 0x7FFFFFFF
local MAX_NAMEPLATE_DIST = 45.0
local SCAN_INTERVAL = 0.25
local NAME_RETRY_INTERVAL = 10.0
local OVERLAY_VERSION = 3
local PHOTO_POSE_MSG_TYPE = 9001
local BUBBLE_LIFETIME = 6.0
local BUBBLE_FADE_IN = 0.12
local BUBBLE_FADE_OUT = 0.65
local BUBBLE_MAX_CHARS = 96
local BUBBLE_MIN_WIDTH = 96
local BUBBLE_MAX_WIDTH = 300
local BUBBLE_PAD_X = 22
local BUBBLE_PAD_Y = 14
local PHOTO_ACTIONS_TABLE_PATH = "Share/BigWorld/Common/Photograph/BigWorldPhotographActions.tab"

local Boot = {}
local state = rawget(_G, "XAscNetBabyloniaBootState")
if not state then
    state = {
        names = {},
        pending = {},
        labels = {},
        bubbleViews = {},
        bubbles = {},
        tracked = {},
        localActor = nil,
        hookedActors = {},
        origAlbum = {},
        poseIdToAnim = nil,
        poseAnimToId = nil,
        lastTrackedCount = -1,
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
else
    state.bubbleViews = state.bubbleViews or {}
    state.bubbles = state.bubbles or {}
    state.hookedActors = state.hookedActors or {}
    state.origAlbum = state.origAlbum or {}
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
    state.bubbleViews = {}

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
    txt.supportRichText = false
    txt.horizontalOverflow = U.HorizontalWrapMode.Overflow
    txt.verticalOverflow = U.VerticalWrapMode.Overflow

    entry = { go = go, rt = rt, txt = txt }
    state.labels[index] = entry
    return entry
end

local function acquireBubble(index)
    local entry = state.bubbleViews[index]
    if entry and not isUnityNil(entry.go) then
        return entry
    end
    local root = ensureOverlay()
    local go, rt = newUiObject("ChatBubble_" .. tostring(index), root.transform)
    rt.anchorMin = U.Vector2(0, 0)
    rt.anchorMax = U.Vector2(0, 0)
    rt.pivot = U.Vector2(0.5, 0)
    rt.sizeDelta = U.Vector2(200, 42)

    local cg = go:AddComponent(typeof(U.CanvasGroup))
    cg.blocksRaycasts = false
    cg.interactable = false

    local bg = go:AddComponent(typeof(UI.Image))
    bg.color = U.Color(0.06, 0.09, 0.14, 0.88)
    bg.raycastTarget = false

    -- Crisp top accent strip (PGR dialogue bubble feel).
    local accentGo, art = newUiObject("Accent", rt)
    art.anchorMin = U.Vector2(0, 1)
    art.anchorMax = U.Vector2(1, 1)
    art.pivot = U.Vector2(0.5, 1)
    art.anchoredPosition = U.Vector2(0, 0)
    art.sizeDelta = U.Vector2(0, 2)
    local accentImg = accentGo:AddComponent(typeof(UI.Image))
    accentImg.color = U.Color(0.38, 0.80, 1.0, 0.90)
    accentImg.raycastTarget = false

    -- Small bottom speech tail diamond.
    local tailGo, tailRt = newUiObject("Tail", rt)
    tailRt.anchorMin = U.Vector2(0.5, 0)
    tailRt.anchorMax = U.Vector2(0.5, 0)
    tailRt.pivot = U.Vector2(0.5, 0.5)
    tailRt.anchoredPosition = U.Vector2(0, -2)
    tailRt.sizeDelta = U.Vector2(8, 8)
    tailRt.localEulerAngles = U.Vector3(0, 0, 45)
    local tailImg = tailGo:AddComponent(typeof(UI.Image))
    tailImg.color = U.Color(0.06, 0.09, 0.14, 0.88)
    tailImg.raycastTarget = false

    local txtGo, trt = newUiObject("Text", rt)
    trt.anchorMin = U.Vector2(0, 0)
    trt.anchorMax = U.Vector2(1, 1)
    trt.offsetMin = U.Vector2(11, 7)
    trt.offsetMax = U.Vector2(-11, -7)
    local txt = txtGo:AddComponent(typeof(UI.Text))
    local font = getDefaultFont()
    if font then txt.font = font end
    txt.fontSize = 16
    txt.alignment = U.TextAnchor.MiddleCenter
    txt.color = U.Color(0.96, 0.98, 1.0, 0.98)
    txt.raycastTarget = false
    txt.supportRichText = false
    txt.horizontalOverflow = U.HorizontalWrapMode.Wrap
    txt.verticalOverflow = U.VerticalWrapMode.Overflow

    entry = { go = go, rt = rt, txt = txt, cg = cg, lastText = nil, width = 200, height = 42 }
    state.bubbleViews[index] = entry
    return entry
end

local function hideAllLabels()
    for _, entry in ipairs(state.labels) do
        pcall(function() entry.go:SetActive(false) end)
    end
    for _, entry in ipairs(state.bubbleViews) do
        pcall(function() entry.go:SetActive(false) end)
    end
end

local function truncateUtf8(str, maxChars)
    local len = #str
    local count = 0
    local i = 1
    while i <= len do
        local b = string.byte(str, i)
        local step = 1
        if b >= 0xF0 then step = 4
        elseif b >= 0xE0 then step = 3
        elseif b >= 0xC0 then step = 2 end
        count = count + 1
        if count > maxChars then
            return str:sub(1, i - 1) .. "..."
        end
        i = i + step
    end
    return str
end

local function extractBubbleText(chatData)
    if type(chatData) ~= "table" then return nil end
    if type(chatData.SenderId) ~= "number" or chatData.SenderId <= 0 then return nil end
    local normalType = (ChatMsgType and ChatMsgType.Normal) or 1
    -- Strictly plain text messages only: omit stickers/stamps (ChatMsgType.Emoji = 2) and system/gift/tips messages.
    if chatData.MsgType ~= normalType then return nil end
    local roomType = (ChatChannelType and ChatChannelType.Room) or 4
    if chatData.ChannelType ~= nil and chatData.ChannelType ~= roomType then return nil end
    local raw = chatData.Content
    if type(raw) ~= "string" then return nil end
    -- Strip rich-text tags and normalize whitespace.
    local text = raw:gsub("<[^>]*>", ""):gsub("[\r\n\t]+", " "):gsub("%s+", " "):match("^%s*(.-)%s*$")
    if not text or text == "" then return nil end
    if text:sub(1, 1) == "/" then return nil end
    -- Defensive guard against sticker/stamp tokens encoded as text (without suppressing normal numbers like "2026").
    if text:match("^%[%d+%]$") or text:match("^%[emoji[^%]]*%]$") then
        return nil
    end
    if text:match("^%d+$") then
        local okEmoji, emojiIcon = pcall(function()
            if XDataCenter and XDataCenter.ChatManager and XDataCenter.ChatManager.GetEmojiIcon then
                return XDataCenter.ChatManager.GetEmojiIcon(text)
            end
            return nil
        end)
        if okEmoji and type(emojiIcon) == "string" and emojiIcon ~= "" then
            return nil
        end
    end
    return truncateUtf8(text, BUBBLE_MAX_CHARS)
end

local function onRoomChatMsg(chatData)
    local ok, err = xpcall(function()
        if not HUB_LEVELS[state.lastHubLevel] then return end
        local text = extractBubbleText(chatData)
        if not text then return end
        local now = U.Time.unscaledTime
        for uid, b in pairs(state.bubbles) do
            if (b.pendingShow and (now - (b.receivedAt or now)) > 15.0)
                or (not b.pendingShow and now >= b.expireAt) then
                state.bubbles[uid] = nil
            end
        end
        local chatOpen = XLuaUiManager and XLuaUiManager.IsUiShow("UiChatServeMain") or state.chatOpenedByMod
        state.bubbles[chatData.SenderId] = {
            text = text,
            receivedAt = now,
            createdAt = now,
            expireAt = now + BUBBLE_LIFETIME,
            pendingShow = chatOpen == true,
        }
    end, debug.traceback)
    if not ok then XLog.Error("Babylonia Social chat bubble: " .. tostring(err)) end
end

local function ensureChatListener()
    if not (XEventManager and XEventId and XEventId.EVENT_CHAT_RECEIVE_ROOM_MSG) then
        return
    end
    if state.chatMsgHandler then
        pcall(XEventManager.RemoveEventListener, XEventId.EVENT_CHAT_RECEIVE_ROOM_MSG, state.chatMsgHandler)
    end
    state.chatMsgHandler = onRoomChatMsg
    pcall(XEventManager.AddEventListener, XEventId.EVENT_CHAT_RECEIVE_ROOM_MSG, onRoomChatMsg)
end

local function ensurePhotographPoseMaps()
    if state.poseIdToAnim and state.poseAnimToId then
        return state.poseIdToAnim, state.poseAnimToId
    end
    local idToAnim = {}
    local animToId = {}
    pcall(function()
        if XTableManager and XTableManager.ReadByIntKey and XTable and XTable.XTableBigWorldPhotographActions then
            local rows = XTableManager.ReadByIntKey(PHOTO_ACTIONS_TABLE_PATH, XTable.XTableBigWorldPhotographActions, "Id")
            if type(rows) == "table" then
                for id, row in pairs(rows) do
                    local anim = row and row.AnimationName
                    if type(id) == "number" and type(anim) == "string" and anim ~= "" then
                        idToAnim[id] = anim
                        if animToId[anim] == nil or id < animToId[anim] then
                            animToId[anim] = id
                        end
                    end
                end
            end
        end
    end)
    if next(idToAnim) ~= nil then
        state.poseIdToAnim = idToAnim
        state.poseAnimToId = animToId
    end
    return idToAnim, animToId
end

local function resolvePoseAnimById(actionId)
    local idToAnim = ensurePhotographPoseMaps()
    local anim = idToAnim[actionId]
    if anim then return anim end
    local ok, cfg = pcall(function()
        return XMVCA and XMVCA.XBigWorldAlbum and XMVCA.XBigWorldAlbum.GetAnimationConfigById
            and XMVCA.XBigWorldAlbum:GetAnimationConfigById(actionId)
    end)
    if ok and cfg and type(cfg.AnimationName) == "string" and cfg.AnimationName ~= "" then
        idToAnim[actionId] = cfg.AnimationName
        return cfg.AnimationName
    end
    return nil
end

local function isActiveLocalPlayerActor(actor)
    local okSelf, isSelf = pcall(function()
        return (actor.IsLocalPlayer or actor.IsPlayer) and not actor.IsBackstage
    end)
    return okSelf and isSelf or false
end

local function findLocalPlayerActor(level)
    if state.localActor and isActiveLocalPlayerActor(state.localActor) then
        return state.localActor
    end
    if not level then return nil end
    local ok, actors = pcall(function() return level:GetActorListCopy() end)
    if not ok or not actors then return nil end
    local count = actors.Count or 0
    for i = 0, count - 1 do
        local actorRef = actors[i]
        if actorRef then
            local okRef, actor = pcall(function()
                if actorRef.IsValid then return actorRef.Actor end
                return nil
            end)
            if okRef and actor and isActiveLocalPlayerActor(actor) then
                state.localActor = actor
                return actor
            end
        end
    end
    return nil
end

local function broadcastLocalPhotoPose(animationName)
    local fight = CS.StatusSyncFight and CS.StatusSyncFight.XFightClient and CS.StatusSyncFight.XFightClient.FightInstance
    local level = fight and fight.CurrentLevel
    local levelId = level and level.LevelId or 0
    if not HUB_LEVELS[levelId] then return end
    local _, animToId = ensurePhotographPoseMaps()
    local name = (type(animationName) == "string" and animationName ~= "") and animationName or "Stand1"
    local actionId = animToId[name]
    if not actionId then return end
    local localActor = findLocalPlayerActor(level)
    if not localActor then return end
    pcall(function()
        localActor:DoBehavior2ScriptEvent(PHOTO_POSE_MSG_TYPE, tostring(actionId), "")
    end)
end

local function applyRemotePhotoPose(actor, animName)
    if not actor or type(animName) ~= "string" or animName == "" then return end
    if animName == "Stand1" then
        -- XNpc.ResetActionState() early-returns on non-local remote actors; use FSMComponent:DoIdle() directly.
        local okIdle = pcall(function()
            local fsm = actor.FSMComponent
            if fsm and fsm.DoIdle then
                fsm:DoIdle()
                return true
            elseif fsm and fsm.DoIdleStand then
                fsm:DoIdleStand()
                return true
            end
            error("no DoIdle")
        end)
        if not okIdle then
            pcall(function()
                local animComp = actor.AnimatorComponent
                if animComp and animComp.PlayAnimation then
                    animComp:PlayAnimation("Stand1", 0, nil)
                end
            end)
        end
        return
    end
    local okFsm = pcall(function()
        local fsm = actor.FSMComponent
        if fsm and fsm.DoCustom then
            fsm:DoCustom(animName)
            return true
        end
        error("no DoCustom")
    end)
    if okFsm then return end
    local okComp = pcall(function()
        local animComp = actor.AnimatorComponent
        if animComp and animComp.PlayAnimation then
            animComp:PlayAnimation(animName, 0, nil)
            return true
        end
        error("no PlayAnimation")
    end)
    if okComp then return end
    pcall(function()
        local tr = actor:GetTransform(true)
        if not isUnityNil(tr) then
            local animator = tr:GetComponentInChildren(typeof(U.Animator))
            if not isUnityNil(animator) then
                animator:CrossFadeInFixedTime(animName, 0.15)
            end
        end
    end)
end

local function detachAllBehaviorHooks()
    if not state.hookedActors then return end
    for uuid, rec in pairs(state.hookedActors) do
        if rec and rec.actor and rec.handler then
            pcall(function() rec.actor:Behavior2ScriptEvent("-", rec.handler) end)
        end
        state.hookedActors[uuid] = nil
    end
end

local function syncRemoteBehaviorHooks(tracked)
    local activeUuids = {}
    for _, item in ipairs(tracked) do
        local okId, uuid = pcall(function() return item.actor.UUID end)
        if okId and type(uuid) == "number" and uuid > 0 then
            activeUuids[uuid] = item.actor
            if not state.hookedActors[uuid] or state.hookedActors[uuid].actor ~= item.actor then
                if state.hookedActors[uuid] then
                    local old = state.hookedActors[uuid]
                    pcall(function() old.actor:Behavior2ScriptEvent("-", old.handler) end)
                end
                local targetActor = item.actor
                local handler = function(msgType, _, intList, _)
                    if msgType ~= PHOTO_POSE_MSG_TYPE or not intList then return end
                    local okCount, cnt = pcall(function() return intList.Count end)
                    if not okCount or not cnt or cnt < 1 then return end
                    local okVal, actionId = pcall(function() return intList[0] end)
                    if not okVal or type(actionId) ~= "number" or actionId <= 0 then return end
                    local animName = resolvePoseAnimById(actionId)
                    if animName then
                        applyRemotePhotoPose(targetActor, animName)
                    end
                end
                local okAttach = pcall(function() targetActor:Behavior2ScriptEvent("+", handler) end)
                if okAttach then
                    state.hookedActors[uuid] = { actor = targetActor, handler = handler }
                end
            end
        end
    end
    for uuid, rec in pairs(state.hookedActors) do
        if not activeUuids[uuid] then
            pcall(function() rec.actor:Behavior2ScriptEvent("-", rec.handler) end)
            state.hookedActors[uuid] = nil
        end
    end
end

local function installAlbumHooks()
    if not (XMVCA and XMVCA.XBigWorldAlbum) then return end
    local album = XMVCA.XBigWorldAlbum
    if type(album.X3CPlayAnimation) == "function" then
        if not state.origAlbum.X3CPlayAnimation then
            state.origAlbum.X3CPlayAnimation = album.X3CPlayAnimation
        end
        local orig = state.origAlbum.X3CPlayAnimation
        album.X3CPlayAnimation = function(self, animationName, ...)
            local res = orig(self, animationName, ...)
            pcall(broadcastLocalPhotoPose, animationName)
            return res
        end
    end
    if type(album.X3CCameraPhotographExit) == "function" then
        if not state.origAlbum.X3CCameraPhotographExit then
            state.origAlbum.X3CCameraPhotographExit = album.X3CCameraPhotographExit
        end
        local orig = state.origAlbum.X3CCameraPhotographExit
        album.X3CCameraPhotographExit = function(self, ...)
            local res = orig(self, ...)
            pcall(broadcastLocalPhotoPose, "Stand1")
            return res
        end
    end
    if type(album.X3CCameraPhotographReset) == "function" then
        if not state.origAlbum.X3CCameraPhotographReset then
            state.origAlbum.X3CCameraPhotographReset = album.X3CCameraPhotographReset
        end
        local orig = state.origAlbum.X3CCameraPhotographReset
        album.X3CCameraPhotographReset = function(self, ...)
            local res = orig(self, ...)
            pcall(broadcastLocalPhotoPose, "Stand1")
            return res
        end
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
    -- Prefer DamageAttribSourceNpcUUID (generated XLua wrap, pure int auto-property without SetSpawner lookup).
    local okTag, tag = pcall(function() return actor.DamageAttribSourceNpcUUID end)
    if okTag and type(tag) == "number" and tag >= SYNTHETIC_UID_MIN and tag <= SYNTHETIC_UID_MAX then
        return tag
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
    local localActor = nil
    local ok, actors = pcall(function() return level:GetActorListCopy() end)
    if not ok or not actors then
        state.tracked = tracked
        state.localActor = nil
        detachAllBehaviorHooks()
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
                if isActiveLocalPlayerActor(actor) then
                    localActor = actor
                else
                    local okUid, uid = pcall(extractPeerUid, actor)
                    if okUid and uid then
                        tracked[#tracked + 1] = { actor = actor, uid = uid }
                        resolvePeerName(uid)
                    end
                end
            end
        end
    end
    state.tracked = tracked
    state.localActor = localActor
    syncRemoteBehaviorHooks(tracked)
    if #tracked ~= state.lastTrackedCount then
        state.lastTrackedCount = #tracked
        if XLog and XLog.Debug then
            pcall(XLog.Debug, string.format("Babylonia Social: tracked=%d (totalActors=%d)", #tracked, count))
        end
    end
end

local function getBabyloniaCamera()
    local ok, cam = pcall(function()
        -- Use XFightClient.GetCameraTransform() directly; XBigWorldGamePlay:GetCamera() only wraps it and logs XLog.Error during load.
        if CS.StatusSyncFight and CS.StatusSyncFight.XFightClient and CS.StatusSyncFight.XFightClient.GetCameraTransform then
            local tr = CS.StatusSyncFight.XFightClient.GetCameraTransform()
            if not isUnityNil(tr) then
                local c = tr:GetComponent(typeof(U.Camera))
                if not isUnityNil(c) then return c end
            end
        elseif XMVCA and XMVCA.XBigWorldGamePlay and XMVCA.XBigWorldGamePlay.GetCamera then
            local c = XMVCA.XBigWorldGamePlay:GetCamera()
            if not isUnityNil(c) then return c end
        end
        return U.Camera.main
    end)
    if ok and not isUnityNil(cam) then
        return cam
    end
    return nil
end

local function resolveRenderPos(fight, actor)
    -- XNpc:GetTransform(true) returns the RLActor Unity Transform (floating-origin already applied).
    local okTr, tr = pcall(function() return actor:GetTransform(true) end)
    if okTr and not isUnityNil(tr) then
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

local function resolveHeadPos(fight, actor)
    -- Track Bip001Head joint so seated/posing characters keep nameplates and chat bubbles right above their head.
    local okHead, headTr = pcall(function() return actor:GetJointTransform("Bip001Head", true) end)
    if okHead and not isUnityNil(headTr) then
        local okPos, pos = pcall(function() return headTr.position end)
        if okPos and pos then
            return U.Vector3(pos.x, pos.y + 0.36, pos.z)
        end
    end
    local base = resolveRenderPos(fight, actor)
    if not base then return nil end
    return U.Vector3(base.x, base.y + 2.05, base.z)
end

local function renderBubbleAt(usedBubbles, bubbleData, screenX, screenY, canvasW, now)
    if not bubbleData or now >= bubbleData.expireAt then
        return usedBubbles
    end
    usedBubbles = usedBubbles + 1
    local view = acquireBubble(usedBubbles)
    if view.lastText ~= bubbleData.text then
        view.lastText = bubbleData.text
        view.txt.text = bubbleData.text
        local prefW = view.txt.preferredWidth or 120
        local boxW = math.max(BUBBLE_MIN_WIDTH, math.min(BUBBLE_MAX_WIDTH, math.ceil(prefW) + BUBBLE_PAD_X))
        view.rt.sizeDelta = U.Vector2(boxW, 42)
        pcall(UI.LayoutRebuilder.ForceRebuildLayoutImmediate, view.rt)
        local prefH = view.txt.preferredHeight or 22
        local boxH = math.max(36, math.min(116, math.ceil(prefH) + BUBBLE_PAD_Y))
        view.width = boxW
        view.height = boxH
        view.rt.sizeDelta = U.Vector2(boxW, boxH)
    end

    local age = now - bubbleData.createdAt
    local remaining = bubbleData.expireAt - now
    local alpha = 1.0
    if age < BUBBLE_FADE_IN then
        alpha = math.max(0.0, age / BUBBLE_FADE_IN)
    elseif remaining < BUBBLE_FADE_OUT then
        alpha = math.max(0.0, remaining / BUBBLE_FADE_OUT)
    end
    view.cg.alpha = alpha

    local halfW = view.width * 0.5 + 12
    local clampedX = math.max(halfW, math.min(canvasW - halfW, screenX))
    view.rt.anchoredPosition = U.Vector2(clampedX, screenY)
    view.go:SetActive(true)
    return usedBubbles
end

local function updateNameplates(fight)
    local cam = getBabyloniaCamera()
    if isUnityNil(cam) then
        hideAllLabels()
        return
    end
    local camPos = cam.transform.position
    local screenW, screenH = U.Screen.width, U.Screen.height
    if screenW <= 0 or screenH <= 0 then
        hideAllLabels()
        return
    end
    local canvasW, canvasH = 1920.0, 1080.0
    if not isUnityNil(state.canvasGo) then
        local okRect, w, h = pcall(function()
            local r = state.canvasGo:GetComponent(typeof(U.RectTransform)).rect
            return r.width, r.height
        end)
        if okRect and w and h and w > 0 and h > 0 then
            canvasW, canvasH = w, h
        end
    end
    local scaleX = canvasW / screenW
    local scaleY = canvasH / screenH
    local now = U.Time.unscaledTime
    local usedLabels = 0
    local usedBubbles = 0

    for uid, b in pairs(state.bubbles) do
        if b.pendingShow then
            b.pendingShow = false
            if (now - (b.receivedAt or now)) > 15.0 then
                state.bubbles[uid] = nil
            else
                b.createdAt = now
                b.expireAt = now + BUBBLE_LIFETIME
            end
        elseif now >= b.expireAt then
            state.bubbles[uid] = nil
        end
    end

    for _, item in ipairs(state.tracked) do
        local headPos = resolveHeadPos(fight, item.actor)
        if headPos then
            local dx = headPos.x - camPos.x
            local dy = headPos.y - camPos.y
            local dz = headPos.z - camPos.z
            local distSq = dx * dx + dy * dy + dz * dz
            if distSq <= (MAX_NAMEPLATE_DIST * MAX_NAMEPLATE_DIST) then
                local sp = cam:WorldToScreenPoint(headPos)
                if sp.z > 0.2 and sp.x >= -100 and sp.x <= screenW + 100 and sp.y >= -50 and sp.y <= screenH + 50 then
                    local sx = sp.x * scaleX
                    local sy = sp.y * scaleY
                    usedLabels = usedLabels + 1
                    local lbl = acquireLabel(usedLabels)
                    lbl.txt.text = resolvePeerName(item.uid)
                    lbl.rt.anchoredPosition = U.Vector2(sx, sy)
                    lbl.go:SetActive(true)

                    local bubble = state.bubbles[item.uid]
                    if bubble then
                        usedBubbles = renderBubbleAt(usedBubbles, bubble, sx, sy + 24, canvasW, now)
                    end
                end
            end
        end
    end

    -- Local player overhead chat bubble (plain text only, no nameplate clutter for self).
    local selfUid = XPlayer and XPlayer.Id or nil
    if selfUid and state.bubbles[selfUid] then
        local selfActor = findLocalPlayerActor(fight and fight.CurrentLevel)
        if selfActor then
            local headPos = resolveHeadPos(fight, selfActor)
            if headPos then
                local sp = cam:WorldToScreenPoint(headPos)
                if sp.z > 0.2 and sp.x >= -100 and sp.x <= screenW + 100 and sp.y >= -50 and sp.y <= screenH + 50 then
                    usedBubbles = renderBubbleAt(usedBubbles, state.bubbles[selfUid], sp.x * scaleX, sp.y * scaleY + 14, canvasW, now)
                end
            end
        end
    end

    for i = usedLabels + 1, #state.labels do
        if not isUnityNil(state.labels[i].go) then
            pcall(function() state.labels[i].go:SetActive(false) end)
        end
    end
    for i = usedBubbles + 1, #state.bubbleViews do
        if not isUnityNil(state.bubbleViews[i].go) then
            pcall(function() state.bubbleViews[i].go:SetActive(false) end)
        end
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
        if not inHub then
            state.tracked = {}
            state.localActor = nil
            state.lastHubLevel = 0
            state.bubbles = {}
            detachAllBehaviorHooks()
        else
            -- Keep scanning & hooking newly spawned peers even when HUD is hidden (e.g. Photo Mode).
            local now = U.Time.unscaledTime
            if (now - state.lastScan) >= SCAN_INTERVAL then
                state.lastScan = now
                scanRemoteActors(level)
            end
        end
        return
    end

    if state.lastHubLevel ~= levelId then
        state.lastHubLevel = levelId
        state.bubbles = {}
        state.localActor = nil
        state.lastScan = 0
        detachAllBehaviorHooks()
        installAlbumHooks()
        -- Re-register after login: XDataCenter.InitBeforeLogin() clears all XEventManager listeners registered at boot.
        ensureChatListener()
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

    detachAllBehaviorHooks()
    installAlbumHooks()
    ensureChatListener()
end

local ok, err = pcall(install)
if not ok then XLog.Error("Babylonia Social boot failed: " .. tostring(err)) end
return Boot
