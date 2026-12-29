-- Builds the Language screen on stand-ins for UGUI, taps through it, and prints each view as JSON rectangles.
-- Args: mod folder, core mod folder, client Lua folder, client language, canvas width.
local mod, core, client, language, width = arg[1], arg[2], arg[3], arg[4], tonumber(arg[5])
table.insert(package.searchers, 2, function(name)
    for _, path in ipairs({mod .. "/" .. name .. ".lua", core .. "/" .. name .. ".lua", client .. "/" .. name:gsub("^%w+/", string.lower) .. ".lua"}) do
        local file = io.open(path, "rb")
        if file then
            local source = file:read("a"):gsub("\r", "")
            file:close()
            return assert(load(source, "@" .. path))
        end
    end
    return "\n\tno module " .. name
end)
local function event()
    local listeners = {}
    return {AddListener = function(_, f) listeners[#listeners + 1] = f end, Invoke = function(...) for _, f in ipairs(listeners) do f(...) end end}
end
local function vector(x, y) return {x = x, y = y} end
local function GameObject(name)
    local go = {name = name, activeSelf = true, components = {}, children = {}}
    function go:SetActive(on) self.activeSelf = on end
    function go:AddComponent(kind)
        local c = {kind = kind, gameObject = self}
        if kind == "RectTransform" then
            c.children = {}
            c.sizeDelta, c.anchoredPosition = vector(100, 100), vector(0, 0)
            function c:SetParent(parent) self.parent = parent table.insert(parent.children, self) end
            function c:GetChild(i) return self.children[i + 1] end
            setmetatable(c, {__index = function(t, k) if k == "childCount" then return #t.children end end})
            self.transform = c
        elseif kind == "Button" then c.onClick = event()
        elseif kind == "InputField" then c.onEndEdit = event() end
        table.insert(self.components, c)
        return c
    end
    return go
end
local prefs, now, opened, requests = {}, 0, nil, {}
typeof = function(class) return class end
CS = {XLuaBehaviour = "Behaviour", XRemoteConfig = {UseNativePtrReader = false}, XTextManager = {},
    XTool = {WaitNativeCoroutine = function(request, callback) request.callback = callback requests[#requests + 1] = request end},
    UnityEngine = {
        GameObject = GameObject, RectTransform = "RectTransform", Canvas = "Canvas", Vector2 = vector, Vector4 = vector, Rect = vector,
        Color = function(r, g, b, a) return {r, g, b, a} end, RenderMode = {}, TextAnchor = {MiddleLeft = "left", MiddleCenter = "center", UpperLeft = "top"},
        HorizontalWrapMode = {}, VerticalWrapMode = {}, TextureFormat = {}, TextureWrapMode = {}, SpriteMeshType = {},
        Texture2D = function() return {SetPixel = function() end, Apply = function() end} end,
        Sprite = {Create = function(_, _, _, _, _, _, border) return {radius = border.x} end},
        Object = {DontDestroyOnLoad = function() end, Destroy = function(go)
            local list = go.transform.parent.children
            for i, child in ipairs(list) do if child == go.transform then table.remove(list, i) break end end
        end},
        Resources = {FindObjectsOfTypeAll = function() return {Length = 1, [0] = {font = "game"}} end},
        Font = {CreateDynamicFontFromOSFont = function() return "system" end},
        Screen = {width = width, height = 1080}, Time = {unscaledTime = 0, realtimeSinceStartup = 0}, Input = {GetKeyDown = function() return false end}, KeyCode = {},
        GUIUtility = {systemCopyBuffer = "  pasted-key \n"},
        Application = {persistentDataPath = "/storage/emulated/0/Android/data/com.kurogame.punishing.grayraven.en/files", OpenURL = function(url) opened = url end},
        PlayerPrefs = {GetString = function(k) return prefs[k] or "" end, SetString = function(k, v) prefs[k] = v end, Save = function() end},
        Debug = {LogError = function(m) error(m) end},
        Networking = {UnityWebRequest = function(url)
            local r = {url = url, headers = {}, downloadHandler = {}}
            function r:SetRequestHeader() end function r:SendWebRequest() return self end function r:Dispose() end
            return r
        end, UploadHandlerRaw = function(b) return b end, DownloadHandlerBuffer = function() return {} end},
        UI = {Image = setmetatable({Type = {}}, {__tostring = function() return "Image" end}), Text = "Text", GraphicRaycaster = "Raycaster",
            Button = "Button", CanvasScaler = {ScaleMode = {}}, Selectable = {Transition = {}},
            InputField = {ContentType = {Password = "password"}, LineType = {}}},
    }}
local real = GameObject
CS.UnityEngine.GameObject = function(name)
    local go = real(name)
    local add = go.AddComponent
    go.AddComponent = function(self, kind)
        local UI = CS.UnityEngine.UI
        return add(self, kind == UI.Image and "Image" or kind == UI.InputField and "InputField" or kind == UI.CanvasScaler and "Scaler" or kind)
    end
    return go
end
XTool = {UObjIsNil = function(o) return o == nil end}
XLog = {Error = function(...) error(table.concat({...}, " ")) end}
local regions = {ja = "IsJPRegion", ko = "IsKRRegion", ["zh-TW"] = "IsTWRegion", en = "IsENRegion"}
XOverseaManager = setmetatable({}, {__index = function(_, k) return function() return k == regions[language] end end})
package.preload["XAscNet/Lang/Index"] = function() return {languages = {{id = "jp", name = "J", tables = {}}, {id = "en", name = "E", tables = {}}}} end
package.preload["XCommon/Fix"] = function() return true end
for _, name in ipairs({"Binary/BinaryTable", "Binary/BinaryPackItem"}) do
    package.preload[name] = function() return {ReadAllContent = print, ReadElementInner = print, ReadSingleRow = print} end
end
local none = function() return "" end
CS.XTextManager = {GetText = none, GetLuaText = none, GetCodeText = none, GetRpcExceptionCodeText = none, FormatString = none}

local Json = require("XCommon/Json")
local Auto = require("XAscNet/XAscNetAutoTranslate")
Auto.Start()
local Screen = require("XAscNet/XAscNetLanguageScreen")
local state = rawget(_G, "XAscNetLanguageScreenState")

local function walk(rect, x, y, visit, clickable)
    local go = rect.gameObject
    if not go.activeSelf then return end
    local cx, cy = x + rect.anchoredPosition.x, y - rect.anchoredPosition.y
    if rect == state.view.window then cx, cy = (width - rect.sizeDelta.x) / 2, (1080 - rect.sizeDelta.y) / 2 end
    for _, c in ipairs(go.components) do visit(c, rect, cx, cy) end
    for _, child in ipairs(rect.children) do walk(child, cx, cy, visit) end
end
local function show(name)
    local items = {}
    walk(state.view.window, 0, 0, function(c, rect, x, y)
        if c.kind == "Image" or c.kind == "Text" then
            local item = {kind = c.kind, x = x, y = y, w = rect.sizeDelta.x, h = rect.sizeDelta.y, color = c.color}
            local parent = rect.parent and rect.parent.gameObject
            if c.kind == "Image" then
                item.radius = c.sprite and c.sprite.radius or 0
                for _, other in ipairs(rect.gameObject.components) do if other.kind == "Button" or other.kind == "InputField" then item.tap = true end end
            else
                for _, other in ipairs(parent.components) do
                    if other.kind == "InputField" then
                        if c == other.placeholder and other.text ~= "" then return end
                        if c == other.textComponent then c.text = other.contentType == "password" and ("*"):rep(#other.text) or other.text end
                    end
                end
                item.text, item.size, item.align, item.font = c.text, c.fontSize, c.alignment, c.font
                item.min = c.resizeTextForBestFit and c.resizeTextMinSize or c.fontSize
                item.wrap = item.min == 18 or rect.sizeDelta.y > 80
            end
            items[#items + 1] = item
            local window = state.view.window.sizeDelta
            local left, top = (width - window.x) / 2, (1080 - window.y) / 2
            assert(x >= left and y >= top and x + item.w <= left + window.x + 0.5 and y + item.h <= top + window.y + 0.5,
                name .. ": outside the window: " .. tostring(item.text or c.kind))
        end
    end)
    print(Json.encode({name = name, width = width, items = items}))
end
local function find(text, any)
    local found
    walk(state.view.window, 0, 0, function(c, rect)
        if c.kind == "Text" and c.text == text and not found then
            if any then found = c end
            local node = rect
            while node and not found do
                for _, other in ipairs(node.gameObject.components) do if other.kind == "Button" then found = other end end
                node = node.parent
            end
        end
    end)
    return assert(found, "no button: " .. text)
end
local T = require("XAscNet/XAscNetLanguageText")
local function t(key) return T[key][language] end
local function tap(text) find(text).onClick.Invoke() end
local function inputs()
    local list = {}
    walk(state.view.window, 0, 0, function(c) if c.kind == "InputField" then list[#list + 1] = c end end)
    return list
end
local function same(a, b, what) if a ~= b then error(("%s: expected %q, got %q"):format(what, tostring(a), tostring(b)), 2) end end
local function answer(code, body)
    local r = table.remove(requests, 1)
    r.responseCode, r.downloadHandler.text = code, body
    r.callback()
end

Screen.Open()
show("start")
same(t("say_choose"), state.view.status.text, "nothing chosen")
local target = language == "ko" and "English" or "한국어"
tap(target)
same(language == "ko" and "en" or "ko", Auto.Settings().target, "one tap chooses a language")
tap(t("machine_hint"))
same(true, Auto.Settings().enabled, "switch")
same(t("need_key"), state.view.status.text, "says what is missing")
tap(t("paste"))
same("pasted-key", Auto.Settings().googleKey, "paste")
show("google")
tap(t("get_key")) assert(opened:find("^https://console%.cloud%.google%.com/"))
tap(t("test"))
same(t("testing"), state.view.status.text, "test")
answer(200, Json.encode({data = {translations = {{translatedText = "안녕하세요, 지휘관님."}}}}))
assert(state.view.status.text:find("안녕하세요", 1, true), "test result")
tap(t("test")) answer(400, "API key not valid")
same(t("err_key"), state.view.status.text, "refused key")
tap("DeepL")
same("deepl", Auto.Settings().provider, "service")
show("deepl")
tap("AI") tap("Ollama")
same("http://127.0.0.1:11434/v1", Auto.Settings().url, "preset")
inputs()[2].onEndEdit.Invoke("  gemma ")
same("gemma", Auto.Settings().model, "typed value")
same(Screen.Status(), state.view.status.text, "status after typing")
show("ai")
tap("Google")
tap(t("lang_custom"))
same(t("need_custom"), state.view.status.text, "custom language")
same(2, #inputs(), "one tap opens its editor")
find(t("empty_customName"), true) find(t("empty_custom"), true)
show("editor-empty")
tap(t("example_own"))
same(t("example_own_text"), Auto.Settings().custom, "example")
tap(t("example_pirate")) same(t("example_pirate_text"), Auto.Settings().custom, "another example")
inputs()[2].onEndEdit.Invoke("my words")
tap(t("example_own")) same("my words", Auto.Settings().custom, "own words are kept") same(t("custom_replace"), state.view.status.text, "asks first")
tap(t("example_own")) same(t("example_own_text"), Auto.Settings().custom, "second tap")
inputs()[1].onEndEdit.Invoke("Varda")
same("Varda", Auto.Settings().customName, "name")
Screen.Render()
show("editor")
tap(t("custom_next"))
same("ai", Auto.Provider(), "a custom language uses the AI") same("google", Auto.Settings().provider, "the choice for other languages stays")
find("Varda")
show("custom")
tap("DeepL") same(t("custom_ai"), state.view.status.text, "why another service cannot be used")
same("google", Auto.Settings().provider, "still the same choice")
tap(t("custom_open")) same(2, #inputs(), "editor again") tap(t("back"))
tap(t("advanced")) tap("50,000") tap(t("font_hint"))
same(50000, Auto.Settings().limit, "limit") same(true, Auto.Settings().font, "font")
show("more")
tap(t("back")) tap("×")
same(false, Screen.IsOpen(), "closed")
Screen.Open()
same(true, Screen.IsOpen(), "opened again")
tap(t("lang_off")) same("off", Auto.Settings().target, "original")
print("ok")
