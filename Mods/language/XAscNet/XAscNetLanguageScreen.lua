-- The Language screen: one window with the languages on the left and the translation service on the right, only the chosen
-- service's fields, and one status line that says in words what is happening. Built from plain UGUI parts, so it depends on
-- no game prefab. Positions are in a 1080-high canvas, from each parent's top left.
local Auto = require("XAscNet/XAscNetAutoTranslate")
local RegionLang = require("XAscNet/XAscNetRegionLang")
local I18n = require("XAscNet/XAscNetI18n")
local TEXT = require("XAscNet/XAscNetLanguageText")
local U = CS.UnityEngine
local UI = U.UI
local Screen = {}

local state = rawget(_G, "XAscNetLanguageScreenState")
if not state then
    state = {sprites = {}}
    rawset(_G, "XAscNetLanguageScreenState", state)
end

local H, PAD = 1000, 48
local COLOR = {
    dim = {0, 0, 0, 0.62}, window = {0.071, 0.078, 0.094, 0.985}, card = {0.118, 0.129, 0.153, 1}, field = {0.043, 0.047, 0.059, 1},
    button = {0.196, 0.212, 0.247, 1}, accent = {0.659, 0.780, 0.980, 1}, ink = {0.043, 0.078, 0.141, 1},
    text = {0.933, 0.941, 0.957, 1}, soft = {0.620, 0.651, 0.702, 1}, faint = {0.420, 0.447, 0.498, 1},
    good = {0.427, 0.835, 0.612, 1}, warn = {0.965, 0.765, 0.369, 1}, bad = {0.965, 0.475, 0.451, 1},
}
local KEY_PAGES = {google = "https://console.cloud.google.com/apis/library/translate.googleapis.com", deepl = "https://www.deepl.com/your-account/keys"}
local PRESETS = {{"OpenAI", "https://api.openai.com/v1"}, {"Ollama", "http://127.0.0.1:11434/v1"}}
local LIMITS = {10000, 50000, 100000, 500000}

local function tr(key, ...) return I18n.Translator(TEXT)(key, ...) end
local function color(name) return U.Color(table.unpack(COLOR[name])) end
local function number(value)
    local digits = tostring(math.floor(tonumber(value) or 0))
    local grouped = digits:reverse():gsub("(%d%d%d)", "%1,"):reverse()
    return (grouped:gsub("^,", ""))
end
local function languageName(target)
    if target.id == "custom" and Auto.Settings().customName ~= "" then return Auto.Settings().customName end
    return tr("lang_" .. target.id:gsub("-", ""))
end

--region Parts
local function safe(callback, ...)
    local ok, err = xpcall(callback, debug.traceback, ...)
    if not ok and rawget(_G, "XLog") then XLog.Error("Language screen: " .. tostring(err)) end
end

local function sprite(radius)
    local cached = state.sprites[radius]
    if cached == false then return false end
    if cached ~= nil and not XTool.UObjIsNil(cached) then return cached end
    state.sprites[radius] = false
    pcall(function()
        local size = radius * 2 + 4
        local texture = U.Texture2D(size, size, U.TextureFormat.RGBA32, false)
        texture.wrapMode = U.TextureWrapMode.Clamp
        for y = 0, size - 1 do
            local dy = math.max(0, math.abs(y + 0.5 - size / 2) - 2)
            for x = 0, size - 1 do
                local dx = math.max(0, math.abs(x + 0.5 - size / 2) - 2)
                texture:SetPixel(x, y, U.Color(1, 1, 1, math.max(0, math.min(1, radius + 0.5 - math.sqrt(dx * dx + dy * dy)))))
            end
        end
        texture:Apply()
        U.Object.DontDestroyOnLoad(texture)
        local created = U.Sprite.Create(texture, U.Rect(0, 0, size, size), U.Vector2(0.5, 0.5), 100, 0,
            U.SpriteMeshType.FullRect, U.Vector4(radius, radius, radius, radius))
        U.Object.DontDestroyOnLoad(created)
        state.sprites[radius] = created
    end)
    return state.sprites[radius]
end

local function place(name, parent, x, y, w, h)
    local go = U.GameObject(name)
    local rect = go:AddComponent(typeof(U.RectTransform))
    rect:SetParent(parent, false)
    rect.anchorMin, rect.anchorMax, rect.pivot = U.Vector2(0, 1), U.Vector2(0, 1), U.Vector2(0, 1)
    rect.anchoredPosition, rect.sizeDelta = U.Vector2(x, -y), U.Vector2(w, h)
    return go, rect
end

local function box(name, parent, x, y, w, h, fill, radius)
    local go, rect = place(name, parent, x, y, w, h)
    local image = go:AddComponent(typeof(UI.Image))
    image.color = color(fill)
    local rounded = radius and sprite(radius)
    if rounded then
        image.sprite = rounded
        image.type = UI.Image.Type.Sliced
    end
    return rect, image, go
end

-- One line shrinks to fit its box; opts.wrap allows several lines.
local function label(parent, value, x, y, w, h, size, fill, opts)
    opts = opts or {}
    local go = place("Text", parent, x, y, w, h)
    local text = go:AddComponent(typeof(UI.Text))
    text.font = opts.font or state.font
    text.fontSize = size
    text.color = color(fill or "text")
    text.alignment = opts.align or U.TextAnchor.MiddleLeft
    text.horizontalOverflow = U.HorizontalWrapMode.Wrap
    text.verticalOverflow = U.VerticalWrapMode.Truncate
    text.resizeTextForBestFit = true
    text.resizeTextMinSize, text.resizeTextMaxSize = opts.wrap and 18 or 16, size
    text.supportRichText = false
    text.raycastTarget = false
    text.text = value
    return text
end

local function button(parent, value, x, y, w, h, fill, textColor, callback, size)
    local rect, image, go = box("Button", parent, x, y, w, h, fill, 14)
    local component = go:AddComponent(typeof(UI.Button))
    component.targetGraphic = image
    component.onClick:AddListener(function() safe(callback) end)
    local text = value and label(rect, value, 14, 0, w - 28, h, size or 28, textColor, {align = U.TextAnchor.MiddleCenter})
    return rect, text, image
end

local function switch(parent, title, hint, x, y, w, on, callback)
    local rect = button(parent, nil, x, y, w, 100, "card", nil, callback)
    label(rect, title, 26, 14, w - 176, 38, 30)
    label(rect, hint, 26, 54, w - 176, 32, 22, "soft")
    local track = box("Track", rect, w - 122, 26, 96, 48, on and "accent" or "button", 24)
    box("Thumb", track, on and 52 or 6, 6, 36, 36, on and "ink" or "soft", 18)
    return rect
end

-- A labelled input. The value is applied when editing ends; the page is not rebuilt then, or a tap on another button that
-- ends the editing would miss its button.
local function field(parent, key, x, y, w, opts)
    opts = opts or {}
    label(parent, tr(key), x + 4, y, w - (opts.headRoom or 0) - 8, 32, 23, "soft")
    local paste = opts.paste and 170 or 0
    local height = opts.lines and opts.lines * 38 + 24 or 76
    local rect, image, go = box("Field", parent, x, y + 38, w - paste, height, "field", 14)
    local where = opts.lines and {wrap = true, align = U.TextAnchor.UpperLeft} or nil
    local value = label(rect, "", 22, opts.lines and 14 or 8, w - paste - 44, height - (opts.lines and 24 or 16), 26, "text", where)
    value.resizeTextForBestFit = false
    if not opts.lines then value.horizontalOverflow = U.HorizontalWrapMode.Overflow end
    local empty = label(rect, tr(opts.empty or key), 22, opts.lines and 14 or 8, w - paste - 44, height - (opts.lines and 24 or 16), 25, "faint", where)
    local input = go:AddComponent(typeof(UI.InputField))
    input.textComponent, input.placeholder, input.targetGraphic = value, empty, image
    if opts.lines then input.lineType = UI.InputField.LineType.MultiLineNewline end
    if opts.secret then input.contentType = UI.InputField.ContentType.Password end
    input.text = Auto.Settings()[key]
    local function apply(text)
        if type(text) ~= "string" then return end
        Auto.Change(key, (text:match("^%s*(.-)%s*$")))
        Screen.Refresh()
    end
    input.onEndEdit:AddListener(function(text) safe(apply, text) end)
    if opts.paste then
        button(parent, tr("paste"), x + w - 156, y + 38, 156, 76, "button", "text", function()
            local copied = U.GUIUtility.systemCopyBuffer
            if type(copied) ~= "string" or not copied:match("%S") then return end
            input.text = copied:match("^%s*(.-)%s*$")
            apply(copied)
        end, 25)
    end
end
--endregion

--region Status
local function problemText(code)
    local ai = Auto.Provider() == "ai"
    if code == 401 or code == 403 or (code == 400 and not ai) then return tr("err_key") end
    if code == 400 or code == 404 then return tr("err_address") end
    if code == 402 or code == 456 then return tr("err_quota") end
    if code == 429 or code >= 500 then return tr("err_busy") end
    if code >= 200 and code < 300 then return tr("err_answer") end
    return tr("err_network")
end

-- What the status line says, its color, and whether translation waits for the player to resume it.
function Screen.Status()
    local target, status = Auto.Target(), Auto.Status()
    if target.id == "off" then return tr("say_choose"), "soft" end
    if status.text == "off" then
        if RegionLang.Active() ~= RegionLang.Selected() and RegionLang.Selected() ~= "off" then return tr("say_restart"), "warn" end
        if RegionLang.Active() ~= "off" and RegionLang.Active() == target.region then return tr("say_official"), "good" end
        if target.region and not RegionLang.Installed(target.region) then return tr("say_no_data"), "warn" end
        return tr("say_off"), "soft"
    end
    if status.text == "running" then return tr("running", languageName(target)), "good" end
    if status.text == "retrying" then return tr("retrying", problemText(status.code)), "warn" end
    if status.text == "stopped_error" then return tr("stopped_error", problemText(status.code)), "bad", true end
    if status.text == "stopped_limit" then return tr("stopped_limit"), "warn", true end
    return tr(status.text), "warn"
end

function Screen.Refresh()
    local view = state.view
    if not (view and Screen.IsOpen()) then return end
    local words, tone, stopped = Screen.Status()
    if state.note then words, tone = state.note.text, state.note.tone end
    local status = Auto.Status()
    view.status.text = words
    view.dot.color = color(tone)
    view.counts.text = tr("counts", number(status.count), number(status.waiting), number(status.sent), number(status.limit),
        number(status.story))
    view.bar.sizeDelta = U.Vector2(status.sent > 0 and math.max(6, view.barWidth * math.min(1, status.sent / math.max(1, status.limit))) or 0, 6)
    view.stopped = stopped
    view.action.text = tr(stopped and "resume" or "test")
end

local function note(text, tone)
    state.note = text and {text = text, tone = tone} or nil
    Screen.Refresh()
end

local function action()
    if state.view.stopped then
        Auto.Retry()
        return note(nil)
    end
    note(tr("testing"), "accent")
    Auto.Test(function(ok, result, code)
        if ok then note(tr("test_ok", result), "good")
        else note(result and tr(result) or problemText(code), "bad") end
    end)
end
--endregion

--region Pages
local function choose(key, value)
    state.note = nil
    Auto.Change(key, value)
    Screen.Render()
end

local function languages(parent, x, y, w)
    label(parent, tr("language"), x, y, w, 40, 26, "soft")
    local gap, tile = 10, (w - 20) / 3 -- three columns: every language fits without paging
    for i, target in ipairs(Auto.TARGETS) do
        local slot = i - 1
        local on = Auto.Settings().target == target.id
        local tx = x + (slot % 3) * (tile + gap)
        local ty = y + 54 + (slot // 3) * 106
        local rect = button(parent, nil, tx, ty, tile, 96, on and "accent" or "card", nil, function()
            if target.id == "custom" then state.page = "custom" end -- straight to where it is described
            choose("target", target.id)
        end)
        local own = target.id == "off" or target.id == "custom"
        label(rect, own and languageName(target) or target.name, 14, 10, tile - 48, 44, 28, on and "ink" or "text",
            not own and {font = state.systemFont} or nil)
        local hint
        if own then hint = tr("hint_" .. target.id)
        elseif target.region and RegionLang.Installed(target.region) then hint = tr("official")
        elseif languageName(target) ~= target.name then hint = languageName(target) end
        label(rect, hint or "", 14, 56, tile - 28, 32, 18, on and "ink" or "soft")
        if on then
            local mark = box("Mark", rect, tile - 32, 14, 22, 22, "ink", 11)
            box("Dot", mark, 7, 7, 8, 8, "accent", 4)
        end
    end
end

local function services(parent, x, y, w)
    local settings = Auto.Settings()
    label(parent, tr("machine_area"), x, y, w, 40, 26, "soft")
    switch(parent, tr("machine"), tr("machine_hint"), x, y + 54, w, settings.enabled, function() choose("enabled", not settings.enabled) end)
    local third = (w - 12 - 16) / 3
    local bar = box("Services", parent, x, y + 170, w, 80, "field", 16)
    for i, id in ipairs(Auto.PROVIDERS) do
        local on = Auto.Provider() == id
        button(bar, tr(id), 6 + (i - 1) * (third + 8), 6, third, 68, on and "button" or "field", on and "text" or "soft",
            function()
                if settings.target == "custom" then return note(tr("custom_ai"), "warn") end
                choose("provider", id)
            end)
    end
    local top = y + 270
    if Auto.Provider() == "ai" then
        local half = (w - 20) / 2
        field(parent, "url", x, top, w, {empty = "need_url", headRoom = 330})
        for i, preset in ipairs(PRESETS) do
            button(parent, preset[1], x + w - 316 + (i - 1) * 162, top - 12, 154, 44, "button", "text", function() choose("url", preset[2]) end, 21)
        end
        field(parent, "model", x, top + 130, half, {empty = "empty_model"})
        if settings.target == "custom" then
            label(parent, tr("lang_custom"), x + half + 24, top + 130, half - 8, 32, 23, "soft")
            button(parent, tr("custom_open"), x + half + 20, top + 168, half, 76, "button", "text", function()
                state.page = "custom"
                Screen.Render()
            end, 26)
        else
            field(parent, "style", x + half + 20, top + 130, half, {empty = "empty_style"})
        end
        field(parent, "key", x, top + 260, w, {empty = "empty_key", secret = true, paste = true})
    else
        local id = settings.provider
        field(parent, id .. "Key", x, top, w, {empty = "empty_key", secret = true, paste = true})
        label(parent, tr(id .. "_hint"), x + 4, top + 134, w - 8, 104, 23, "soft", {wrap = true, align = U.TextAnchor.UpperLeft})
        button(parent, tr("get_key"), x, top + 252, w, 76, "button", "text", function() U.Application.OpenURL(KEY_PAGES[id]) end, 26)
    end
end

-- The custom language: its name, a free description, and examples to start from.
local EXAMPLES = {"example_own", "example_pirate", "example_esperanto"}
local function custom(parent, x, y, w)
    local confirm
    field(parent, "customName", x, y, w, {empty = "empty_customName"})
    field(parent, "custom", x, y + 130, w, {empty = "empty_custom", lines = 7})
    local top = y + 474
    label(parent, tr("custom_examples"), x + 4, top, w - 8, 36, 24, "soft")
    local third = (w - 32) / 3
    for i, id in ipairs(EXAMPLES) do
        button(parent, tr(id), x + (i - 1) * (third + 16), top + 44, third, 76, "button", "text", function()
            -- The player's own words are replaced only by a second tap.
            local own = Auto.Settings().custom ~= ""
            for _, example in ipairs(EXAMPLES) do own = own and Auto.Settings().custom ~= tr(example .. "_text") end
            if own and confirm ~= id then
                confirm = id
                return note(tr("custom_replace"), "warn")
            end
            Auto.Change("customName", tr(id))
            choose("custom", tr(id .. "_text"))
        end, 25)
    end
    button(parent, tr("custom_next"), x, top + 142, w, 76, "accent", "ink", function()
        state.page = nil
        Screen.Render()
    end, 28)
end

local function more(parent, x, y, w)
    local settings, half = Auto.Settings(), (w - 48) / 2
    local right = x + half + 48
    switch(parent, tr("story"), tr("story_hint"), x, y, half, settings.story, function() choose("story", not settings.story) end)
    switch(parent, tr("font"), tr("font_hint"), x, y + 116, half, settings.font, function() choose("font", not settings.font) end)
    label(parent, tr("privacy"), x + 4, y + 240, half - 8, 110, 23, "soft", {wrap = true, align = U.TextAnchor.UpperLeft})
    label(parent, tr("limit"), right + 4, y, half - 8, 36, 25, "soft")
    local quarter = (half - 12 - 24) / 4
    local bar = box("Limits", parent, right, y + 46, half, 80, "field", 16)
    for i, limit in ipairs(LIMITS) do
        local on = settings.limit == limit
        button(bar, number(limit), 6 + (i - 1) * (quarter + 8), 6, quarter, 68, on and "button" or "field", on and "text" or "soft",
            function() choose("limit", limit) end, 25)
    end
    label(parent, tr("file"), right + 4, y + 156, half - 8, 36, 25, "soft")
    local card = box("File", parent, right, y + 200, half, 110, "field", 14)
    label(card, Auto.CachePath(), 22, 10, half - 44, 90, 21, "text", {wrap = true})
    button(parent, tr("reload"), right, y + 326, half, 76, "button", "text", function()
        Auto.Retry()
        note(tr("reloaded", number(Auto.Status().count)), "good")
    end, 26)
    local detail = Auto.Status().detail
    if detail and detail:match("%S") then
        label(parent, tr("last_error"), x + 4, y + 440, w - 8, 36, 25, "soft")
        local errors = box("Error", parent, x, y + 484, w, 140, "field", 14)
        label(errors, detail, 22, 12, w - 44, 116, 21, "bad", {wrap = true, align = U.TextAnchor.UpperLeft})
    end
end
--endregion

function Screen.Render()
    local view = state.view
    for i = view.window.childCount - 1, 0, -1 do
        local child = view.window:GetChild(i).gameObject
        child:SetActive(false)
        U.Object.Destroy(child)
    end
    local parent, w = view.window, view.width
    label(parent, tr(state.page == "custom" and "custom_edit" or "title"), PAD, 26, w - 520, 60, 40)
    button(parent, tr(state.page and "back" or "advanced"), w - PAD - 84 - 16 - 230, 22, 230, 68, "button", "text", function()
        state.page, state.note = not state.page and "more" or nil, nil
        Screen.Render()
    end, 26)
    button(parent, "×", w - PAD - 84, 22, 84, 68, "button", "text", Screen.Close, 40)

    local inner = w - PAD * 2
    local card = box("Status", parent, PAD, 110, inner, 104, "card", 16)
    local _, dot = box("Dot", card, 28, 31, 18, 18, "soft", 9)
    view.dot = dot
    view.status = label(card, "", 64, 14, inner - 64 - 260, 48, 30)
    view.counts = label(card, "", 64, 58, inner - 64 - 260, 32, 21, "soft")
    view.barWidth = inner - 32
    box("Bar", card, 16, 96, view.barWidth, 4, "field", 2)
    view.bar = box("Used", card, 16, 95, 6, 6, "accent", 3)
    local _, words = button(card, tr("test"), inner - 236, 16, 212, 68, "accent", "ink", action, 27)
    view.action = words

    if state.page == "more" then
        more(parent, PAD, 246, inner)
    elseif state.page == "custom" then
        custom(parent, PAD, 240, inner)
    else
        local left = math.floor(inner * 0.44)
        languages(parent, PAD, 236, left)
        services(parent, PAD + left + 48, 236, inner - left - 48)
    end
    Screen.Refresh()
end

local function findFont()
    local texts = U.Resources.FindObjectsOfTypeAll(typeof(UI.Text))
    for i = 0, texts.Length - 1 do
        if texts[i].font then return texts[i].font end
    end
end

local function create()
    state.font = findFont()
    assert(state.font, "no game font is loaded yet")
    -- Language names use their own script, which the game's font of another region may not have.
    local ok, system = pcall(function() return U.Font.CreateDynamicFontFromOSFont and U.Font.CreateDynamicFontFromOSFont("Arial", 32) end)
    if ok and system ~= nil and not XTool.UObjIsNil(system) then
        U.Object.DontDestroyOnLoad(system)
        state.systemFont = system
    else
        state.systemFont = state.font
    end
    local go = U.GameObject("AscNetLanguage") -- the translator skips everything under a name that starts with AscNet
    go:AddComponent(typeof(U.RectTransform))
    U.Object.DontDestroyOnLoad(go)
    local canvas = go:AddComponent(typeof(U.Canvas))
    canvas.renderMode = U.RenderMode.ScreenSpaceOverlay
    canvas.sortingOrder = 32761
    local scaler = go:AddComponent(typeof(UI.CanvasScaler))
    scaler.uiScaleMode = UI.CanvasScaler.ScaleMode.ScaleWithScreenSize
    scaler.referenceResolution = U.Vector2(1920, 1080)
    scaler.matchWidthOrHeight = 1
    go:AddComponent(typeof(UI.GraphicRaycaster))
    local dim, image, shade = box("Dim", go.transform, 0, 0, 0, 0, "dim")
    dim.anchorMin, dim.anchorMax, dim.sizeDelta = U.Vector2(0, 0), U.Vector2(1, 1), U.Vector2(0, 0)
    local outside = shade:AddComponent(typeof(UI.Button))
    outside.transition, outside.targetGraphic = UI.Selectable.Transition.None, image
    outside.onClick:AddListener(function() safe(Screen.Close) end)
    local width = math.max(1240, math.min(1640, 1080 * U.Screen.width / math.max(1, U.Screen.height) - 120))
    local window = box("Window", go.transform, 0, 0, width, H, "window", 28)
    window.anchorMin, window.anchorMax, window.pivot = U.Vector2(0.5, 0.5), U.Vector2(0.5, 0.5), U.Vector2(0.5, 0.5)
    window.anchoredPosition = U.Vector2(0, 0)
    local behaviour = go:AddComponent(typeof(CS.XLuaBehaviour))
    behaviour.LuaLateUpdate = function()
        if U.Input.GetKeyDown(U.KeyCode.Escape) then return safe(Screen.Close) end
        if U.Time.unscaledTime >= (state.next or 0) then
            state.next = U.Time.unscaledTime + 0.5
            safe(Screen.Refresh)
        end
    end
    state.root, state.view = go, {window = window, width = width}
end

function Screen.IsOpen() return state.root ~= nil and not XTool.UObjIsNil(state.root) and state.root.activeSelf end

function Screen.Open()
    if state.root == nil or XTool.UObjIsNil(state.root) then create() end
    state.page, state.note = nil, nil
    state.root:SetActive(true)
    Screen.Render()
end

function Screen.Close()
    if Screen.IsOpen() then state.root:SetActive(false) end
end

return Screen
