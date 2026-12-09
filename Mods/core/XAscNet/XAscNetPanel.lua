-- Runtime-built UGUI overlay panel shared by the GM menu and the Mod List. XAscNetPanel.New(opts) returns an
-- independent panel; opts: name (GameObject), title (root page), tag (log prefix), init(panel) (fills the root page on
-- first open, or on every open when rebuild is set), translate(label) and translateRefreshed(text) (optional).
local XAscNetPanel = {}
local I18n = require("XAscNet/XAscNetI18n")
local U = CS.UnityEngine
local UI = U.UI
local ES = U.EventSystems
local white = U.Color(1, 1, 1, 1)
local isAndroid = U.Application.platform == U.RuntimePlatform.Android
local font
local sprites = {}
local COMMON_TEXT = {
    Back = {en = "Back", ja = "戻る", ko = "뒤로", ["zh-CN"] = "返回", ["zh-TW"] = "返回"},
    Close = {en = "Close", ja = "閉じる", ko = "닫기", ["zh-CN"] = "关闭", ["zh-TW"] = "關閉"},
    ["Enter value"] = {en = "Enter value", ja = "値を入力", ko = "값 입력", ["zh-CN"] = "输入值", ["zh-TW"] = "輸入值"},
}

local function makeRoundedSprite(size, radius, border)
    local key = size .. ":" .. radius .. ":" .. (border and 1 or 0)
    if sprites[key] then return sprites[key] end
    local ok, sp = pcall(function()
        local tex = U.Texture2D(size, size, U.TextureFormat.RGBA32, false)
        tex.wrapMode = U.TextureWrapMode.Clamp
        local half = size * 0.5
        local inner = half - radius
        for y = 0, size - 1 do
            local dy = math.max(0, math.abs(y + 0.5 - half) - inner)
            for x = 0, size - 1 do
                local dx = math.max(0, math.abs(x + 0.5 - half) - inner)
                local a = math.max(0, math.min(1, 0.5 - (math.sqrt(dx * dx + dy * dy) - radius)))
                tex:SetPixel(x, y, U.Color(1, 1, 1, a))
            end
        end
        tex:Apply()
        local b = border or radius
        return U.Sprite.Create(tex, U.Rect(0, 0, size, size), U.Vector2(0.5, 0.5), 100, 0,
            U.SpriteMeshType.FullRect, U.Vector4(b, b, b, b))
    end)
    if ok and sp then sprites[key] = sp end
    return sprites[key]
end
local function object(name, parent)
    local go = U.GameObject(name)
    local rect = go:AddComponent(typeof(U.RectTransform))
    if parent then rect:SetParent(parent, false) end
    return go, rect
end
local function stretch(rect, left, bottom, right, top)
    rect.anchorMin = U.Vector2(0, 0)
    rect.anchorMax = U.Vector2(1, 1)
    rect.offsetMin = U.Vector2(left or 0, bottom or 0)
    rect.offsetMax = U.Vector2(-(right or 0), -(top or 0))
end
local function image(go, color, radius)
    local component = go:AddComponent(typeof(UI.Image))
    component.color = color
    if radius and radius > 0 then
        local sp = makeRoundedSprite(64, radius)
        if sp then
            component.sprite = sp
            component.type = UI.Image.Type.Sliced
        end
    end
    return component
end
local function row(go, height)
    local layout = go:AddComponent(typeof(UI.LayoutElement))
    local resolved = height or (isAndroid and 64 or 58)
    layout.preferredHeight = resolved
    layout.minHeight = resolved
end

function XAscNetPanel.New(opts)
    if not isAndroid and (opts.edge or opts.edgeLabel) then
        -- The side drawer is for touch screens; on PC the centered window stays as it was.
        local plain = {}
        for key, value in pairs(opts) do plain[key] = value end
        plain.edge, plain.edgeLabel = nil, nil
        opts = plain
    end
    local Panel = {}
    local activeEdge = opts.edge and U.PlayerPrefs.GetString("AscNet." .. opts.name .. ".HandleSide", opts.edge) or nil
    if activeEdge ~= "left" and activeEdge ~= "right" then activeEdge = opts.edge end
    local root, window, windowRect, sheetRect, backdrop, backdropImage, handle, handleRect, handleGroup, handleMoved
    local gripRect, body, title, backBtnGo, status, current, top, building, scroll, initialized
    local animOpen, animProgress, animActive = false, 0, false
    local snapActive, snapFromX, snapToX, snapProgress = false, 0, 0, 0
    local stack = {}
    local function translate(value)
        value = tostring(value or "")
        local translated = opts.translate and opts.translate(value) or value
        if translated == value and COMMON_TEXT[value] then
            return I18n.Pick(COMMON_TEXT[value])
        end
        return translated
    end
    function Panel.SetStatus(message, isError)
        if not status then return end
        status.text = tostring(message)
        status.color = isError and U.Color(1, 0.25, 0.25, 1) or U.Color(0.4, 0.95, 0.65, 1)
    end
    local function report(message)
        Panel.SetStatus(message, true)
        local logger = rawget(_G, "XLog")
        if logger and logger.Error then pcall(logger.Error, opts.tag .. " " .. tostring(message)) end
    end
    local function safe(callback, ...)
        if not callback then return true end
        local args = table.pack(...)
        local ok, result = xpcall(function() return callback(table.unpack(args, 1, args.n)) end, debug.traceback)
        if not ok then report(result) end
        return ok, result
    end
    Panel.Safe = safe
    local function listen(event, callback)
        event:AddListener(function(...) safe(callback, ...) end)
    end
    local function text(parent, name, value, size)
        local go, rect = object(name, parent)
        stretch(rect, 12, 4, 12, 4)
        local component = go:AddComponent(typeof(UI.Text))
        component.font = font
        component.fontSize = size or (isAndroid and 25 or 23)
        component.color = white
        component.alignment = U.TextAnchor.MiddleLeft
        component.horizontalOverflow = U.HorizontalWrapMode.Wrap
        component.verticalOverflow = U.VerticalWrapMode.Truncate
        component.raycastTarget = false
        component.text = translate(value)
        return component, rect
    end
    local function button(parent, name, callback, radius)
        local go, rect = object(name, parent)
        local bgColor = opts.edge and U.Color(0.157, 0.161, 0.176, 1) or U.Color(0.16, 0.20, 0.27, 1)
        local background = image(go, bgColor, radius or (opts.edge and 12 or 0))
        local component = go:AddComponent(typeof(UI.Button))
        component.targetGraphic = background
        text(rect, "TxtName", name)
        listen(component.onClick, callback)
        return component, rect
    end
    local function page(name, parent)
        local go, rect = object(name, body)
        stretch(rect)
        local layout = go:AddComponent(typeof(UI.VerticalLayoutGroup))
        layout.spacing = isAndroid and 10 or 7
        layout.childControlWidth = true
        layout.childControlHeight = true
        layout.childForceExpandWidth = true
        layout.childForceExpandHeight = false
        local fitter = go:AddComponent(typeof(UI.ContentSizeFitter))
        fitter.verticalFit = UI.ContentSizeFitter.FitMode.PreferredSize
        rect.anchorMin = U.Vector2(0, 1)
        rect.anchorMax = U.Vector2(1, 1)
        rect.pivot = U.Vector2(0.5, 1)
        rect.anchoredPosition = U.Vector2(0, 0)
        local result = {go = go, rect = rect, name = name, parent = parent, refreshers = {}}
        go:SetActive(false)
        return result
    end
    local function clear(level)
        for i = level.rect.childCount - 1, 0, -1 do
            local child = level.rect:GetChild(i)
            child.gameObject:SetActive(false)
            U.Object.Destroy(child.gameObject)
        end
        level.refreshers = {}
    end
    local function refresh(level)
        for _, entry in ipairs(level.refreshers) do
            safe(entry.callback, entry.text)
            if opts.translateRefreshed then entry.text.text = opts.translateRefreshed(entry.text.text) end
        end
    end
    local function show(level)
        if current then current.go:SetActive(false) end
        current = level
        level.go:SetActive(true)
        scroll.content = level.rect
        scroll.verticalNormalizedPosition = 1
        local names, cursor = {}, level
        while cursor do table.insert(names, 1, cursor.name); cursor = cursor.parent end
        title.text = table.concat(names, "  ›  ")
        if backBtnGo and opts.edge then backBtnGo:SetActive(#stack > 0) end
        refresh(level)
    end
    local function create()
        local texts = U.Resources.FindObjectsOfTypeAll(typeof(UI.Text))
        for i = 0, texts.Length - 1 do
            if texts[i].font then font = texts[i].font; break end
        end
        assert(font, "No game UI font available yet; open the menu after the login screen appears")
        local go, rect = object(opts.name)
        root = go
        U.Object.DontDestroyOnLoad(root)
        local canvas = go:AddComponent(typeof(U.Canvas))
        canvas.renderMode = U.RenderMode.ScreenSpaceOverlay
        canvas.sortingOrder = 32760
        local scaler = go:AddComponent(typeof(UI.CanvasScaler))
        scaler.uiScaleMode = UI.CanvasScaler.ScaleMode.ScaleWithScreenSize
        scaler.referenceResolution = U.Vector2(1920, 1080)
        scaler.matchWidthOrHeight = opts.edge and 1 or 0.5
        go:AddComponent(typeof(UI.GraphicRaycaster))
        local drawerWidth = opts.edge and 680 or 1180
        if opts.edge then
            local bdRect
            backdrop, bdRect = object("Backdrop", rect)
            stretch(bdRect)
            backdropImage = image(backdrop, U.Color(0, 0, 0, 0))
            local bdBtn = backdrop:AddComponent(typeof(UI.Button))
            bdBtn.transition = UI.Selectable.Transition.None
            listen(bdBtn.onClick, function() Panel.Close() end)
            backdrop:SetActive(false)
        end
        window, windowRect = object("Window", rect)
        local function applyEdgeLayout()
            if activeEdge == "right" then
                windowRect.anchorMin = U.Vector2(1, 0.5)
                windowRect.anchorMax = U.Vector2(1, 0.5)
                windowRect.pivot = U.Vector2(1, 0.5)
            elseif activeEdge == "left" then
                windowRect.anchorMin = U.Vector2(0, 0.5)
                windowRect.anchorMax = U.Vector2(0, 0.5)
                windowRect.pivot = U.Vector2(0, 0.5)
            else
                windowRect.anchorMin = U.Vector2(0.5, 0.5)
                windowRect.anchorMax = U.Vector2(0.5, 0.5)
            end
            if activeEdge and not animActive then
                local hiddenX = activeEdge == "left" and -(drawerWidth + 24) or (drawerWidth + 24)
                windowRect.anchoredPosition = animOpen and U.Vector2(0, 0) or U.Vector2(hiddenX, 0)
            end
            if handleRect and (activeEdge == "left" or activeEdge == "right") then
                local left = activeEdge == "left"
                local side = left and 0 or 1
                handleRect.anchorMin = U.Vector2(side, 1)
                handleRect.anchorMax = U.Vector2(side, 1)
                handleRect.pivot = U.Vector2(side, 1)
                local positionKey = "AscNet." .. opts.name .. ".HandleY"
                local savedY = math.max(-900, math.min(-24, U.PlayerPrefs.GetFloat(positionKey, -140)))
                handleRect.anchoredPosition = U.Vector2(0, savedY)
            end
        end
        windowRect.sizeDelta = opts.edge and U.Vector2(drawerWidth, 1080) or U.Vector2(1180, 920)
        if opts.edge then
            local borderImg = image(window, U.Color(1, 1, 1, 0.10), 18)
            local inner, innerRect = object("Sheet", windowRect)
            stretch(innerRect, 1, 0, 1, 0)
            image(inner, U.Color(0.122, 0.125, 0.133, 0.975), 18)
            sheetRect = innerRect
            borderImg.raycastTarget = true
        else
            image(window, U.Color(0.035, 0.045, 0.065, 0.98))
            sheetRect = windowRect
        end
        if opts.edgeLabel then
            local component
            component, handleRect = button(rect, "EdgeHandle", function()
                if handleMoved then handleMoved = false else Panel.Open() end
            end, 10)
            handle = component.gameObject
            handleGroup = handle:AddComponent(typeof(U.CanvasGroup))
            handleGroup.alpha = 0.38
            local label = handle.transform:Find("TxtName"):GetComponent(typeof(UI.Text))
            if activeEdge == "left" or activeEdge == "right" then
                local left = activeEdge == "left"
                local side = left and 0 or 1
                handleRect.anchorMin = U.Vector2(side, 1)
                handleRect.anchorMax = U.Vector2(side, 1)
                handleRect.pivot = U.Vector2(side, 1)
                handleRect.sizeDelta = U.Vector2(24, 172)
                local positionKey = "AscNet." .. opts.name .. ".HandleY"
                local function clampY(value)
                    return math.max(-900, math.min(-24, value))
                end
                local background = handle:GetComponent(typeof(UI.Image))
                background.color = U.Color(0.025, 0.027, 0.032, 0.97)
                local innerBezel, innerBezelRect = object("Bezel", handleRect)
                stretch(innerBezelRect, 1, 1, 1, 1)
                image(innerBezel, U.Color(0.169, 0.176, 0.192, 0.96), 9)
                label.text = ""
                local grip
                grip, gripRect = object("Grip", handleRect)
                gripRect.anchorMin = U.Vector2(0.5, 0.5); gripRect.anchorMax = U.Vector2(0.5, 0.5)
                gripRect.sizeDelta = U.Vector2(5, 64); gripRect.anchoredPosition = U.Vector2(0, 0)
                image(grip, U.Color(0.89, 0.89, 0.89, 0.72), 2.5)
                local trigger = handle:AddComponent(typeof(ES.EventTrigger))
                local startX, startY = 0, 0
                local function on(eventType, callback)
                    local entry = ES.EventTrigger.Entry()
                    entry.eventID = eventType
                    listen(entry.callback, callback)
                    trigger.triggers:Add(entry)
                end
                on(ES.EventTriggerType.PointerDown, function()
                    handleMoved = false
                    snapActive = false
                    startX = U.Input.mousePosition.x
                    startY = U.Input.mousePosition.y
                    handleGroup.alpha = 1
                    handleRect.localScale = U.Vector3(1.12, 1.06, 1)
                end)
                on(ES.EventTriggerType.Drag, function()
                    local pointerX = U.Input.mousePosition.x
                    local pointerY = U.Input.mousePosition.y
                    if math.abs(pointerX - startX) > 8 or math.abs(pointerY - startY) > 8 then handleMoved = true end
                    local scale = 1080 / math.max(1, U.Screen.height)
                    local canvasW = U.Screen.width * scale
                    local canvasX = pointerX * scale
                    local canvasY = pointerY * scale
                    local posX = activeEdge == "left" and math.max(0, math.min(canvasW - 24, canvasX - 12))
                        or math.min(0, math.max(-(canvasW - 24), canvasX - canvasW + 12))
                    handleRect.anchoredPosition = U.Vector2(posX, clampY(canvasY - 994))
                end)
                on(ES.EventTriggerType.PointerUp, function()
                    handleGroup.alpha = 0.38
                    handleRect.localScale = U.Vector3(1, 1, 1)
                    if handleMoved then
                        local curX = handleRect.anchoredPosition.x
                        local curY = handleRect.anchoredPosition.y
                        local newEdge = U.Input.mousePosition.x < U.Screen.width * 0.5 and "left" or "right"
                        local scale = 1080 / math.max(1, U.Screen.height)
                        local canvasW = U.Screen.width * scale
                        if newEdge ~= activeEdge then
                            if newEdge == "left" then
                                curX = curX + (canvasW - 24)
                            else
                                curX = curX - (canvasW - 24)
                            end
                            activeEdge = newEdge
                            U.PlayerPrefs.SetString("AscNet." .. opts.name .. ".HandleSide", activeEdge)
                        end
                        U.PlayerPrefs.SetFloat(positionKey, curY)
                        U.PlayerPrefs.Save()
                        applyEdgeLayout()
                        snapFromX = curX
                        snapToX = 0
                        snapProgress = 0
                        snapActive = true
                        handleRect.anchoredPosition = U.Vector2(snapFromX, curY)
                    end
                end)
            else
                handleRect.anchorMin = U.Vector2(1, 0.5)
                handleRect.anchorMax = U.Vector2(1, 0.5)
                handleRect.pivot = U.Vector2(1, 0.5)
                handleRect.sizeDelta = U.Vector2(64, 180)
                handleRect.anchoredPosition = U.Vector2(0, 0)
                label.text = translate(opts.edgeLabel)
                label.alignment = U.TextAnchor.MiddleCenter
            end
            handle:SetActive(false)
        end
        local titleRect
        title, titleRect = text(sheetRect, "Path", opts.title, 25)
        titleRect.anchorMin = U.Vector2(0, 1); titleRect.anchorMax = U.Vector2(1, 1)
        titleRect.offsetMin = U.Vector2(20, -64); titleRect.offsetMax = U.Vector2(-240, -8)
        local backButton, backRect = button(sheetRect, "Back", function()
            if #stack > 0 then show(table.remove(stack)) end
        end, opts.edge and 24 or 0)
        backRect.anchorMin = U.Vector2(1, 1); backRect.anchorMax = U.Vector2(1, 1)
        backRect.offsetMin = U.Vector2(-230, -58); backRect.offsetMax = U.Vector2(-125, -8)
        local closeButton, closeRect = button(sheetRect, "Close", function() Panel.Close() end, opts.edge and 24 or 0)
        closeRect.anchorMin = U.Vector2(1, 1); closeRect.anchorMax = U.Vector2(1, 1)
        closeRect.offsetMin = U.Vector2(-115, -58); closeRect.offsetMax = U.Vector2(-10, -8)
        backBtnGo = backButton.gameObject
        if opts.edge then
            title.fontSize = 28
            titleRect.offsetMin = U.Vector2(24, -84); titleRect.offsetMax = U.Vector2(-156, -12)
            backRect.offsetMin = U.Vector2(-132, -72); backRect.offsetMax = U.Vector2(-84, -24)
            closeRect.offsetMin = U.Vector2(-72, -72); closeRect.offsetMax = U.Vector2(-24, -24)
            backButton:GetComponent(typeof(UI.Image)).color = U.Color(1, 1, 1, 0.08)
            closeButton:GetComponent(typeof(UI.Image)).color = U.Color(1, 1, 1, 0.08)
            local backLabel = backButton.transform:Find("TxtName"):GetComponent(typeof(UI.Text))
            backLabel.text = "‹"; backLabel.fontSize = 32; backLabel.alignment = U.TextAnchor.MiddleCenter
            local closeLabel = closeButton.transform:Find("TxtName"):GetComponent(typeof(UI.Text))
            closeLabel.text = "×"; closeLabel.fontSize = 28; closeLabel.alignment = U.TextAnchor.MiddleCenter
            local div, divRect = object("HeaderDivider", sheetRect)
            divRect.anchorMin = U.Vector2(0, 1); divRect.anchorMax = U.Vector2(1, 1)
            divRect.offsetMin = U.Vector2(20, -87); divRect.offsetMax = U.Vector2(-20, -86)
            image(div, U.Color(1, 1, 1, 0.10))
        end
        applyEdgeLayout()
        local viewport, viewportRect = object("Viewport", sheetRect)
        if opts.edge then
            stretch(viewportRect, 18, 62, 18, 96)
            image(viewport, U.Color(0, 0, 0, 0))
        else
            stretch(viewportRect, 16, 100, 16, 76)
            image(viewport, U.Color(0.06, 0.07, 0.09, 1))
        end
        viewport:AddComponent(typeof(UI.RectMask2D))
        body = viewportRect
        scroll = viewport:AddComponent(typeof(UI.ScrollRect))
        scroll.viewport = viewportRect
        scroll.horizontal = false
        scroll.movementType = UI.ScrollRect.MovementType.Clamped
        local statusRect
        status, statusRect = text(sheetRect, "Error", "", 18)
        statusRect.anchorMin = U.Vector2(0, 0); statusRect.anchorMax = U.Vector2(1, 0)
        statusRect.offsetMin = U.Vector2(16, 8); statusRect.offsetMax = U.Vector2(-16, 92)
        -- Same bridge the game's XSceneAnimPlayer uses; it only ticks while the panel is active.
        local behaviour = go:AddComponent(typeof(CS.XLuaBehaviour))
        behaviour.LuaLateUpdate = function()
            if U.Input.GetKeyDown(U.KeyCode.Escape) and Panel.IsOpen() then
                if #stack > 0 then show(table.remove(stack)) else Panel.Close() end
            end
            if opts.edge and animActive then
                local dt = U.Time.unscaledDeltaTime
                if animOpen then
                    animProgress = math.min(1, animProgress + dt * 5.6)
                else
                    animProgress = math.max(0, animProgress - dt * 6.8)
                end
                local t = 1 - math.pow(1 - animProgress, 3)
                local hiddenX = activeEdge == "left" and -(drawerWidth + 24) or (drawerWidth + 24)
                windowRect.anchoredPosition = U.Vector2(hiddenX * (1 - t), 0)
                if backdropImage then backdropImage.color = U.Color(0, 0, 0, 0.45 * t) end
                if (animOpen and animProgress >= 1) or (not animOpen and animProgress <= 0) then
                    animActive = false
                    if not animOpen then
                        window:SetActive(false)
                        if backdrop then backdrop:SetActive(false) end
                        if handle then handle:SetActive(true) else root:SetActive(false) end
                    end
                end
            end
            if snapActive and handleRect then
                snapProgress = math.min(1, snapProgress + U.Time.unscaledDeltaTime * 7.5)
                local t = 1 - math.pow(1 - snapProgress, 3)
                handleRect.anchoredPosition = U.Vector2(snapFromX + (snapToX - snapFromX) * t, handleRect.anchoredPosition.y)
                if snapProgress >= 1 then snapActive = false end
            end
        end
        top = page(opts.title)
        current = top
        building = current
    end
    -- Menus are only defined while the panel builds a page. A definition outside a build comes from the game's
    -- XHotReload re-running a reloaded manager's Init(): build it into an inactive scratch page (callers such as
    -- the shipped GM Init use the returned controls), then rebuild from opts.init on the next open.
    local discard
    local function host()
        if building then return building end
        initialized = false
        if not discard then
            local go, rect = object("AscNetDiscardedMenu")
            go:SetActive(false)
            discard = {go = go, rect = rect, refreshers = {}}
        end
        return discard
    end
    -- The shipped optional column span is irrelevant to this single-column layout.
    function Panel:AddBoxRow(items)
        local parent = host()
        local strip, stripRect = object("ModBoxRow", parent.rect)
        row(strip, 92)
        local h = strip:AddComponent(typeof(UI.HorizontalLayoutGroup))
        h.spacing = 12
        h.childControlWidth = true; h.childControlHeight = true
        h.childForceExpandWidth = true; h.childForceExpandHeight = true
        for _, item in ipairs(items) do
            local btn = button(stripRect, item.label, item.onClick, 12)
            local lbl = btn.transform:Find("TxtName"):GetComponent(typeof(UI.Text))
            lbl.alignment = U.TextAnchor.MiddleCenter
            lbl.fontSize = 21
            lbl.color = U.Color(0.89, 0.89, 0.89, 1)
        end
        return strip
    end
    function Panel:AddButton(name, callback, span)
        local parent = host()
        local component = button(parent.rect, translate(name), callback)
        row(component.gameObject)
        return component
    end
    function Panel:AddToggle(name, callback)
        local parent = host()
        local go, rect = object(translate(name), parent.rect)
        row(go)
        local background = image(go, opts.edge and U.Color(0.157, 0.161, 0.176, 1) or U.Color(0.13, 0.17, 0.23, 1), opts.edge and 12 or 0)
        local component = go:AddComponent(typeof(UI.Toggle))
        component.targetGraphic = background
        local track, trackRect = object("Track", rect)
        trackRect.anchorMin = U.Vector2(1, 0.5); trackRect.anchorMax = U.Vector2(1, 0.5)
        trackRect.sizeDelta = U.Vector2(56, 32); trackRect.anchoredPosition = U.Vector2(-46, 0)
        image(track, U.Color(0.235, 0.251, 0.263, 1), 16)
        local offThumb, offRect = object("OffThumb", trackRect)
        offRect.anchorMin = U.Vector2(0, 0.5); offRect.anchorMax = U.Vector2(0, 0.5)
        offRect.sizeDelta = U.Vector2(18, 18); offRect.anchoredPosition = U.Vector2(14, 0)
        image(offThumb, U.Color(0.557, 0.569, 0.561, 1), 9)
        local check, checkRect = object("Check", trackRect)
        stretch(checkRect, 2, 2, 2, 2)
        component.graphic = image(check, U.Color(0.659, 0.780, 0.980, 1), 14)
        local onThumb, onRect = object("OnThumb", checkRect)
        onRect.anchorMin = U.Vector2(1, 0.5); onRect.anchorMax = U.Vector2(1, 0.5)
        onRect.sizeDelta = U.Vector2(22, 22); onRect.anchoredPosition = U.Vector2(-14, 0)
        image(onThumb, U.Color(0.024, 0.180, 0.435, 1), 11)
        local _, labelRect = text(rect, "TxtName", name)
        labelRect.offsetMax = U.Vector2(-94, -4)
        listen(component.onValueChanged, callback)
        return component
    end
    function Panel:AddInput(name, callback, numeric)
        local parent = host()
        local go, rect = object(translate(name), parent.rect)
        row(go, isAndroid and 96 or 78)
        image(go, opts.edge and U.Color(0.094, 0.098, 0.106, 1) or U.Color(0.1, 0.13, 0.18, 1), opts.edge and 12 or 0)
        local label, labelRect = text(rect, "Label", name, isAndroid and 21 or 19)
        labelRect.anchorMin = U.Vector2(0, 0.5)
        local value, valueRect = text(rect, "Value", "", isAndroid and 25 or 23)
        valueRect.anchorMax = U.Vector2(1, 0.5)
        local placeholder = text(rect, "Placeholder", "Enter value", isAndroid and 22 or 20)
        stretch(placeholder.rectTransform, 12, 4, 12, 4)
        placeholder.rectTransform.anchorMax = U.Vector2(1, 0.5)
        placeholder.color = U.Color(0.55, 0.6, 0.65, 1)
        local component = go:AddComponent(typeof(UI.InputField))
        component.textComponent = value
        component.placeholder = placeholder
        component.targetGraphic = go:GetComponent(typeof(UI.Image))
        if numeric then component.contentType = UI.InputField.ContentType.IntegerNumber end
        -- GM inputs are ids, IPs and module names: surrounding whitespace is never meaningful and breaks lookups.
        listen(component.onEndEdit, function(text, ...)
            if type(text) == "string" then text = text:match("^%s*(.-)%s*$") end
            return callback(text, ...)
        end)
        return component
    end
    function Panel:AddText(name, refresher, height, size)
        local parent = host()
        if opts.edge then
            local card, cardRect = object("InfoCard", parent.rect)
            row(card, height or 82)
            image(card, U.Color(0.145, 0.149, 0.161, 1), 12)
            local component, tRect = text(cardRect, "Text", name, size)
            stretch(tRect, 18, 10, 18, 10)
            component.color = U.Color(0.769, 0.780, 0.773, 1)
            if refresher then table.insert(parent.refreshers, {text = component, callback = refresher}) end
            return component
        end
        local component = text(parent.rect, "Text", name, size)
        row(component.gameObject, height or 80)
        if refresher then table.insert(parent.refreshers, {text = component, callback = refresher}) end
        return component
    end
    function Panel:AddSubMenu(name, builder, rebuildOnOpen)
        local parent = host()
        local level
        local btn = self:AddButton(name, function()
            if not level then level = page(translate(name), parent) end
            if not level.built or rebuildOnOpen then
                clear(level)
                building = level
                local ok = safe(builder)
                building = nil
                level.built = ok
            end
            table.insert(stack, parent)
            show(level)
        end)
        if opts.edge then
            local lbl = btn.transform:Find("TxtName")
            if lbl then lbl:GetComponent(typeof(U.RectTransform)).offsetMax = U.Vector2(-52, -4) end
            local arrow, arrowRect = text(btn.transform, "Arrow", "›", 30)
            arrowRect.anchorMin = U.Vector2(1, 0); arrowRect.anchorMax = U.Vector2(1, 1)
            arrowRect.offsetMin = U.Vector2(-46, 0); arrowRect.offsetMax = U.Vector2(-12, 0)
            arrow.alignment = U.TextAnchor.MiddleCenter
            arrow.color = U.Color(0.659, 0.780, 0.980, 0.95)
        end
        return btn
    end
    function Panel.IsOpen()
        if root == nil then return false end
        if opts.edge then return animOpen end
        if handle then return window.activeSelf end
        return root.activeSelf
    end
    function Panel.ShowHandle()
        if not opts.edgeLabel then return false end
        if not root then
            local ok, failure = pcall(create)
            if not ok then
                local logger = rawget(_G, "XLog")
                if logger and logger.Error then logger.Error("AscNet panel handle failed: " .. tostring(failure)) end
                if root then U.Object.Destroy(root) end
                root, window, windowRect, backdrop, backdropImage, handle, handleGroup, current, top, building, status =
                    nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, nil
                return false
            end
        end
        animOpen, animProgress, animActive = false, 0, false
        root:SetActive(true)
        if backdrop then backdrop:SetActive(false) end
        window:SetActive(false)
        handle:SetActive(true)
        return true
    end
    function Panel.Close()
        if not root or not Panel.IsOpen() then return end
        if opts.edge then
            animOpen = false
            animActive = true
            return
        end
        if handle then
            window:SetActive(false)
            handle:SetActive(true)
        else
            root:SetActive(false)
        end
    end
    function Panel.Open()
        if Panel.IsOpen() then return end
        if not root then
            if not safe(create) then
                if root then U.Object.Destroy(root) end
                root, window, windowRect, backdrop, backdropImage, handle, handleGroup, current, top, building, status =
                    nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, nil
                return
            end
        end
        root:SetActive(true)
        if handle then handle:SetActive(false) end
        if opts.edge then
            if backdrop then backdrop:SetActive(true) end
            window:SetActive(true)
            animOpen = true
            animActive = true
        elseif handle then
            window:SetActive(true)
        end
        Panel.SetStatus("")
        if not initialized or opts.rebuild then
            initialized = true
            if discard then U.Object.Destroy(discard.go); discard = nil end
            stack = {}
            if current ~= top then current.go:SetActive(false); current = top end
            clear(top)
            building = top
            safe(opts.init, Panel)
            building = nil
        end
        show(current)
    end
    function Panel.Toggle()
        if Panel.IsOpen() then Panel.Close() else Panel.Open() end
    end
    return Panel
end

return XAscNetPanel
