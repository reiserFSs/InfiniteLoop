-- Runs Mods/language against stand-ins for the client. Args: mod folder, core mod folder, client Lua folder.
local mod, core, client = arg[1], arg[2], arg[3]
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
local function same(expected, actual, what)
    if expected ~= actual then error(("%s: expected %q, got %q"):format(what, tostring(expected), tostring(actual)), 2) end
end

local time, prefs, files, requests, onScreen, constructors = 0, {}, {}, {}, {}, true
local nextId = 0
local function text(value, parents, input)
    nextId = nextId + 1
    local id, node = nextId, nil
    for _, name in ipairs(parents or {"UiMain"}) do node = {name = name, parent = node} end
    local component = {text = value, font = "game", isActiveAndEnabled = true, transform = node}
    function component:GetInstanceID() return id end
    function component:GetComponentInParent() return input and {} or nil end
    table.insert(onScreen, component)
    return component
end
local function array(list)
    local out = {Length = #list}
    for i, value in ipairs(list) do out[i - 1] = value end
    return out
end
local function newRequest(url, method, body)
    local request = {url = url, method = method, headers = {}, body = body, downloadHandler = {text = ""}}
    function request:SetRequestHeader(name, value) self.headers[name] = value end
    function request:SendWebRequest() table.insert(requests, self) return self end
    function request:Dispose() end
    return request
end
typeof = function(class) return class end
CS = {
    UnityEngine = {
        Time = {realtimeSinceStartup = 0},
        Application = {persistentDataPath = "/data"},
        UI = {Text = "Text", InputField = "InputField"},
        Object = {FindObjectsOfType = function(class) return array(class == "Text" and onScreen or {}) end, DontDestroyOnLoad = function() end},
        Font = {GetOSInstalledFontNames = function() return array({"Meiryo"}) end, CreateDynamicFontFromOSFont = function(name) return name end},
        PlayerPrefs = {GetString = function(k) return prefs[k] or "" end, SetString = function(k, v) prefs[k] = v end, Save = function() end},
        Networking = {
            UnityWebRequest = setmetatable({Put = function(url, body) return newRequest(url, "PUT", body) end},
                {__call = function(_, url, method) assert(constructors, "stripped") return newRequest(url, method) end}),
            UploadHandlerRaw = function(body) return body end,
            DownloadHandlerBuffer = function() return {text = ""} end,
        },
    },
    System = {IO = {
        Directory = {CreateDirectory = function() end},
        File = {
            Exists = function(path) return files[path] ~= nil end, ReadAllText = function(path) return files[path] end,
            AppendAllText = function(path, content) files[path] = (files[path] or "") .. content end,
        },
    }},
    XTool = {WaitNativeCoroutine = function(request, callback) request.callback = callback end},
    XRemoteConfig = {UseNativePtrReader = false},
}
XTool = {UObjIsNil = function(o) return o == nil end}
-- No XScheduleManager: the client clears its timers after the MODs start, so nothing may depend on one.
local behaviour, behaviours = nil, 0
CS.XLuaBehaviour = "XLuaBehaviour"
CS.UnityEngine.GameObject = function()
    return {AddComponent = function() behaviours = behaviours + 1 behaviour = {enabled = true} return behaviour end}
end
XLog = {Error = function(message) error(message) end}
XPlayer = {Name = "Fokii"}
local BinaryTable = {ReadAllContent = function(self) return self.rows end, ReadElementInner = function(self, i) return self.rows[i] end}
package.preload["Binary/BinaryTable"] = function() return BinaryTable end
package.preload["Binary/BinaryPackItem"] = function() return {ReadAllContent = function() end, ReadSingleRow = function() end} end

-- The official half, with data for Japanese already on screen.
local official, region = {}, {active = "off", selected = "off"}
package.preload["XAscNet/XAscNetRegionLang"] = function()
    return {
        Active = function() return region.active end, IsShown = function(value) return official[value] == true end,
        Select = function(id) region.selected = id or "off" return true end,
    }
end

-- The game's own class system and story nodes, on stand-ins for what they touch.
string.Utf8Len = utf8.len
XMain = {IsEditorDebug = false}
require("XCommon/XClass")
XEventManager = {AddEventListener = function() end, RemoveEventListener = function() end, DispatchEvent = function() end}
XEventId = {}
XScheduleManager = nil
XMovieConfigs = {IsMovieVoiceMuted = function() return false end, TYPE_WRITER_SPEED = 0.03}
XDataCenter = {MovieManager = {
    ParamToNumber = function(value) return tonumber(value) or 0 end, ReplacePlayerName = function(value) return (value:gsub("【kuroname】", "Fokii")) end,
    GetCurPlayingMovieId = function() return 1 end, GetIsAutoPlay = function() return false end, GetSpeed = function() return 1 end,
    PushInReviewDialogList = function() end, GetReviewDialogList = function() return {} end,
}}
XUiHelper = {ConvertLineBreakSymbol = function(value) return (value:gsub("\\n", "\n")) end}
XMVCA = {XMovie = {
    FormatContent = function(_, value) return XUiHelper.ConvertLineBreakSymbol(XDataCenter.MovieManager.ReplacePlayerName(value or "")) end,
    SplitParam = function() return {} end, ParamToNumber = function(_, value) return tonumber(value) or 0 end,
}}
CS.UnityEngine.Color = {white = "white"}
package.preload["XUi/XUiMovie/XUiGridSingleDialog"] = function() return {} end
require("XMovieActions/XMovieActionBase")

local Json = require("XCommon/Json")
local Auto = require("XAscNet/XAscNetAutoTranslate")
local function run(ticks)
    for _ = 1, ticks or 1 do
        time = time + 0.25
        CS.UnityEngine.Time.realtimeSinceStartup = time
        behaviour.LuaLateUpdate()
    end
end
local function take()
    local request = table.remove(requests, 1)
    assert(request, "no request was sent: " .. Json.encode(Auto.Status()))
    return request, Json.decode(request.body or request.uploadHandler)
end
local function answer(request, code, body)
    request.responseCode, request.downloadHandler.text = code, body
    if code ~= 200 then request.error = "HTTP error" end
    request.callback()
end
local function answerAi(translate, wrap)
    local request, body = take()
    local out = {}
    for id, value in pairs(Json.decode(body.messages[2].content)) do out[id] = translate(value) end
    answer(request, 200, Json.encode({choices = {{message = {content = (wrap or "%s"):gsub("%%s", function() return Json.encode(out) end)}}}}))
    return request, body
end

-- Masking
local key, values = Auto.Mask("<color=#ff0000>Fokii</color> dealt 1,250.5 damage, {0} left.")
same("<color=#ff0000>{{N}}</color> dealt {{1}} damage, {0} left.", key, "mask")
same("残り{0}、Fokiiが1,250.5", Auto.Unmask("残り{0}、{{N}}が{{1}}", values), "unmask")
assert(Auto.Valid("<b>{{1}}</b> x", "<b>{{1}}</b> y") and not Auto.Valid("<b>{{1}}</b> x", "{{1}} y") and not Auto.Valid("a {{1}}", "a {{1}} {{1}}"))
local odd = "#a=b\\n\\\n<size=30>c</size>"
same(odd .. "!", Auto.Parse("\239\187\191# note\r\n" .. Auto.Line(odd, odd .. "!"))[odd], "file format")

-- Off by default, and nothing is sent until it is fully set up
Auto.Start()
Auto.Start()
same(1, behaviours, "one frame hook, however often it is started")
local confirm = text("Confirm")
run(8)
same(0, #requests, "requests while off")
Auto.Change("enabled", true)
same("off", Auto.Status().text, "no language chosen")
Auto.Change("target", "ja")
same("jp", region.selected, "one choice sets both halves")
same("need_key", Auto.Status().text, "Google is the default and needs a key")
Auto.Change("provider", "ai")
same("need_url", Auto.Status().text, "status")
run(8)
Auto.Change("url", "http://example.com/v1") Auto.Change("model", "m") Auto.Change("key", "secret")
same("need_https", Auto.Status().text, "plain http outside the own network")
do
    local saved = Auto.Settings().url
    for _, url in ipairs({"http://elsewhere.example#.local", "http://elsewhere.example?.local", "http://elsewhere.example\\.local"}) do
        Auto.Change("url", url)
        assert(Auto.Status().text == "need_https" or Auto.Status().text == "need_url", url .. " must not pass as local")
    end
    Auto.Change("url", saved)
end
for _, host in ipairs({"localhost:11434", "127.0.0.1", "192.168.1.5:80", "172.20.0.1"}) do
    Auto.Change("url", "http://" .. host .. "/v1")
    same("http://" .. host .. "/v1/chat/completions", Auto.Endpoint(), "local address")
end
for _, bad in ipairs({"http://127.0.0.1.evil.com/v1", "http://127.0.0.1@evil.com/v1", "http://1920.168.1.1.evil/v1", "ftp://x"}) do
    Auto.Change("url", bad)
    same(nil, (Auto.Endpoint()), bad)
end
same(0, #requests, "requests before setup")
Auto.Change("url", "https://ai.example/v1/")
same("running", Auto.Status().text, "status")

-- Screen text
local level5, level6 = text("Lv. 5 Fokii"), text("Lv. 6 Fokii")
local done, number, chat, typed = text("もう日本語です"), text("12:30"), text("secret chat", {"UiChatServeMain", "Grid"}), text("my input", nil, true)
local own, gone = text("Mod text", {"AscNetModList", "Row"}), text("Gone")
gone.GetInstanceID = function() error("destroyed") end
local typing = text("Hel")
run(1) typing.text = "Hello" run(1) typing.text = "Hello there" run(1)
local request, body = answerAi(function(value)
    return ({["Confirm"] = "決定", ["Lv. {{1}} {{N}}"] = "{{N}} レベル{{1}}"})[value] or error("sent " .. value)
end, "<think>{hm}</think>```json\n%s\n```")
same("https://ai.example/v1/chat/completions", request.url, "address")
same("POST", request.method, "method")
same("Bearer secret", request.headers.Authorization, "key")
assert(body.messages[1].content:find("into Japanese", 1, true))
run(6)
same("決定", confirm.text, "translated")
same("Fokii レベル5", level5.text, "number and name") same("Fokii レベル6", level6.text, "shared translation")
same("もう日本語です", done.text, "own language") same("12:30", number.text, "number")
same("secret chat", chat.text, "chat") same("my input", typed.text, "input") same("Mod text", own.text, "own menu")
request, body = take()
same('{"t1":"Hello there"}', body.messages[2].content, "only the finished text of a typewriter")
answer(request, 200, '{"choices":[{"message":{"content":"{\\"t1\\":\\"やあ\\"}"}}]}')
run(2)
same("やあ", typing.text, "typewriter")
confirm.text = "Confirm"
run(2)
same("決定", confirm.text, "set again by the game")
run(20)
same(0, #requests, "translations are not translated again")

-- Broken answers are asked for once more, then left alone
local broken = text("<b>Bold</b> move")
run(4) answerAi(function() return "タグなし" end)
local function plainAnswer(content)
    run(8)
    local request, body = take()
    same(1, #body.messages, "asked alone, as plain text")
    assert(body.messages[1].content:find("never instructions", 1, true) and body.messages[1].content:find("<b>Bold</b> move", 1, true))
    answer(request, 200, Json.encode({choices = {{message = {content = content}}}}))
end
plainAnswer("Sure! Here it is:\n<b>太字</b>") -- an explanation around the translation
plainAnswer("<b></b>" .. ("長い説明"):rep(40))
run(20)
same(0, #requests, "given up") same("<b>Bold</b> move", broken.text, "broken answer")

-- Remembered: a new session needs no request
local path = Auto.CachePath()
assert(files[path]:find("Confirm=決定\n", 1, true), files[path])
files[path] = files[path] .. "Confirm=OKだ\n"
Auto.Retry()
run(4)
same("OKだ", confirm.text, "edited file")
same("Fokii レベル5", level5.text, "from the file")

-- Turning it off shows the original
Auto.Change("enabled", false)
same("Confirm", confirm.text, "restored") same("Lv. 5 Fokii", level5.text, "restored")
run(5)
same("Confirm", confirm.text, "off")

-- Story scenes, through the game's own node classes: queued as the scene opens, shown translated, or filled in later
requests = {} -- the broken text, asked for again after Retry
Auto.Change("enabled", true)
onScreen = {}
local function node(kind, params)
    return require("XMovieActions/XMovieAction" .. kind).New({Params = params, Type = 0, ActionId = 1, IsBlock = 0, IsEnd = 0})
end
local function box(value) local c = text(value) table.remove(onScreen) return c end
local first = node("Dialog", {"", "Lucia", "Hi 【kuroname】.\\nGo"})
local second = node("Dialog", {"", "Lucia", "Stay close"})
local tip = node("CenterTips", {"Chapter one", "", "30"})
local choice = node("Selection", {"", "Run", "2", "Wait", "3"})
local full = node("FullScreenDialogNew", {"Long ago"})
local old = node("FullScreenDialog", {"Far away"})
local talk3d = node("Dialog3D", {"1", "Over here"})
CS.UnityEngine.TextAnchor = CS.UnityEngine.TextAnchor or {}
XDataCenter.MovieManager.ParamToNumber = XDataCenter.MovieManager.ParamToNumber or function(value) return tonumber(value) or 0 end
XMVCA.XMovie.ParamToNumber = XMVCA.XMovie.ParamToNumber or function(_, value) return tonumber(value) or 0 end
XMVCA.XMovie.ExtractGenderContent = XMVCA.XMovie.ExtractGenderContent or function(_, value) return value end
XMVCA.XMovie.EnumConst = XMVCA.XMovie.EnumConst or {}
XMVCA.XMovie.EnumConst.ANCHOR_ALIGNMENT_TYPE = {MIDDLE = 1}
string.IsNilOrEmpty = string.IsNilOrEmpty or function(value) return value == nil or value == "" end
XMovieConfigs.IsMovieVoiceMuted = function() return false end
XDataCenter.MovieManager.GetCurPlayingMovieId = function() return 1 end
local title = node("LeftTitleAppear", {"Old town", "At dusk", "OLD TOWN", "", ""})
local theme = node("Theme", {"Part two", "The return", "logo", ""})
local placed = node("TextAppear", {"t1", "Somewhere", "0", "0", "0", "0", "0", "0", "1", "0", "0", "1", "1"})
local review = node("AddReview", {"Liv", "Noted", "0"})
same(17, Auto.Status().story, "story lines seen as the scene opens")
local asked = {}
local function answerStory()
    while requests[1] do
        local request, body = take()
        local out = {}
        for id, value in pairs(Json.decode(body.messages[2].content)) do
            asked[value] = (asked[value] or 0) + 1
            out[id] = "訳:" .. value
        end
        answer(request, 200, Json.encode({choices = {{message = {content = Json.encode(out)}}}}))
        run(4)
    end
end

-- Shown before the answer: the game's text first, translated in place when it comes, whatever the box is
local words, name = box(""), box("")
local active = {gameObject = {activeSelf = true, SetActiveEx = function() end}}
words.gameObject, name.gameObject = active.gameObject, active.gameObject
first.UiRoot = {TxtWords = words, TxtName = name, PanelDialog = active, DialogTypeWriter = {Play = function() end}, SetBtnNextCallback = function() end,
    Actors = {}, SpineActors = {}}
XMVCA.XMovie.EnumConst = {ACTION_TYPE = {}}
first:OnEnter() -- the game's own method: it writes the box and starts its typewriter
same("Hi Fokii.\nGo", words.text, "not translated yet") same("Lucia", name.text, "speaker before the answer")
run(1)
local request, body = take()
local first20 = Json.decode(body.messages[2].content)
same("Lucia", first20.t1, "what is on screen goes first") same("Hi {{N}}.\nGo", first20.t2, "with its speaker") same(nil, first20.t3, "without the rest of the scene")
table.insert(requests, 1, request)
local tipMid, tipLeft = box(""), box("")
tip.UiRoot = {PanelCenterTip = {gameObject = {SetActiveEx = function() end}}, TxtCenterTipDescMid = tipMid, TxtCenterTipDescLeft = tipLeft, PanelCenterTipBg = {}}
for _, c in ipairs({tipMid, tipLeft}) do c.gameObject = {SetActiveEx = function() end} end
tip:OnEnter()
same("<size=30>Chapter one</size>", tipMid.text, "tip before the answer")
run(4)
answerStory()
same("<size=30>訳:Chapter one</size>", tipMid.text, "tip filled in, markup kept")
same("<size=30>訳:Chapter one</size>", tipLeft.text, "tip filled in")
for value, times in pairs(asked) do same(1, times, "asked once: " .. value) end

-- Already translated when shown
second:GenDialogContent()
same("訳:Stay close", second.DialogContent, "dialogue") same("Stay close", second.Content, "the node keeps its own text")
first:GenDialogContent()
same("訳:Hi Fokii.\nGo", first.DialogContent, "dialogue with a name")
same(0, #requests, "nothing is asked twice")
tipMid.isActiveAndEnabled, tipLeft.isActiveAndEnabled = false, false
same("訳:Hi Fokii.\nGo", words.text, "the line on screen is filled in") same("訳:Lucia", name.text, "speaker")

-- The other nodes: choices, both full screen styles and the 3D scenes
local buttons
local ran = {}
choice.UiRoot = {PanelSelectRight = setmetatable({}, {__index = function() error("panel") end})}
local ok = pcall(choice.OnEnter, choice)
same(false, ok, "the game's own error is not swallowed")
same("Run", choice.OriginalSelectList[1].DialogContent, "choices keep their own text")
local fullBox = box("")
full.UiRoot = {GetPanelFullScreenDialogNew = function()
    return {Open = function() end, CreateEmptyDialog = function() end, ShowImgNext = function() end, ShowDialogUiObjs = {{GetObject = function() return fullBox end}},
        ShowDialog = function(_, content) fullBox.text = content return 1 end}
end, SetBtnNextCallback = function() end}
full:OnEnter()
same("訳:Long ago", fullBox.text, "full screen") same("Long ago", full.OriginContent, "node text")
local grid = {TxtWords = box("")}
local Old = require("XMovieActions/XMovieActionFullScreenDialog")
old.GetCurDialogGrid = function() return grid end
old.GetDialogGridFromPool = function() error("stop") end
ok = pcall(old.ShowOneContent, old, "Far away")
same(false, ok, "the old full screen node is hooked and keeps its errors")
CS.Movie = {XMovie3DManager = {GetRoleConfig = function() return {Name = "Liv"} end}}
XLuaAudioManager = {}
handler = function() end
local words3d, name3d = box(""), box("")
talk3d.UiRoot = {GetModelActor = function() end, Panel3D = {TxtWords = words3d, TxtName = name3d, SetDialogActive = function() end, RegisterBtnSkipDialog = function() end,
    PlayTypeWriter = function(_, who, content) words3d.text, name3d.text = content, who end}}
talk3d:OnEnter()
same("訳:Over here", words3d.text, "3D scene")
run(4) answerStory()
same("訳:Liv", name3d.text, "3D speaker")
-- Title cards, themes, placed text and the log
local function boxes(names)
    local list = {}
    for _, key in ipairs(names) do list[key] = box("") list[key].gameObject = {SetActiveEx = function() end} end
    return list
end
local tipBoxes = boxes({"TxtLocation", "TxtSubtitle", "TxtLocationEn", "TxtSubtitle2", "TxtSubtitle3"})
title.UiRoot = {PanelLeftTitle = {gameObject = {SetActiveEx = function() end}}, PanelLocationTip = {GetObject = function(_, key)
    return tipBoxes[key] or {gameObject = {PlayTimelineAnimation = function() end}}
end}}
XOverseaManager = {IsOverSeaRegion = function() return true end}
local themeBoxes = boxes({"TxtTitle", "TxtContent", "TxtContent2"})
themeBoxes.SetUiSprite, themeBoxes.ImgLogo, themeBoxes.PanelTheme = function() end, {}, {gameObject = {SetActiveEx = function() end}}
theme.UiRoot = themeBoxes
local placedBox = box("")
local grid = {GetObject = function() return placedBox end}
placed.UiRoot = {AppearText = function(_, _, _, content) placedBox.text = content return grid end, GetText = function() return grid end,
    SetBtnNextCallback = function() end}
local log = {}
XDataCenter.MovieManager.PushInReviewDialogList = function(role, content) log[#log + 1] = role .. "/" .. content end
title:OnRunning() theme:OnEnter() placed:OnEnter()
run(4) answerStory()
same("訳:Old town", tipBoxes.TxtLocation.text, "title") same("訳:At dusk", tipBoxes.TxtSubtitle.text, "subtitle")
same("OLD TOWN", tipBoxes.TxtLocationEn.text, "the English decoration stays") same("Old town", title.Title, "node text")
same("訳:Part two", themeBoxes.TxtTitle.text, "theme") same("訳:The return", themeBoxes.TxtContent.text, "theme text")
same("訳:Somewhere", placedBox.text, "placed text")
review:OnEnter() review:OnPassedActionRun() review:OnPassedActionSkip()
same("訳:Liv/訳:Noted", log[3], "log") same(3, #log, "one entry each way") same("Noted", review.DialogContent, "node text")
for _, list in ipairs({tipBoxes, themeBoxes}) do
    for _, item in pairs(list) do if type(item) == "table" and item.text then item.isActiveAndEnabled = false end end
end
placedBox.isActiveAndEnabled = false

words.isActiveAndEnabled, name.isActiveAndEnabled, fullBox.isActiveAndEnabled, words3d.isActiveAndEnabled, name3d.isActiveAndEnabled = false, false, false, false, false


-- A dialect of the same language has its own file, and changing it drops the request in flight
onScreen = {text("今日は寒い")}
run(4) same(0, #requests, "Japanese into Japanese")
Auto.Change("style", "関西弁 100%")
assert(Auto.CachePath() ~= path)
run(4)
local late, sent = take()
assert(sent.messages[1].content:find("関西弁 100%", 1, true))
Auto.Change("style", "")
answer(late, 200, '{"choices":[{"message":{"content":"{\\"t1\\":\\"寒いわ\\"}"}}]}')
run(4) same("今日は寒い", onScreen[1].text, "late answer")

-- Official wording is left alone, unless a style is wanted or it is another language's
region.active, official = "jp", {["決定"] = true, ["勝利\\n条件"] = true}
Auto.Retry()
onScreen = {text("決定"), text("勝利\n条件")}
run(6) same(0, #requests, "official text")
region.active = "cn"
Auto.Retry()
run(6) same(1, #requests, "another language's official text")
region.active, requests = "jp", {}
Auto.Change("style", "関西弁")
run(6) same(1, #requests, "official text in a style")
Auto.Change("style", "")
region.active, official, requests = "off", {}, {}

-- DeepL
Auto.Change("provider", "deepl") Auto.Change("deeplKey", "abc:fx")
onScreen = {text("Use <color=red>A & B</color> 3 times")}
run(4)
request, body = take()
same("https://api-free.deepl.com/v2/translate", request.url, "DeepL address")
same("DeepL-Auth-Key abc:fx", request.headers.Authorization, "DeepL key")
same('Use <x id="1"/>A &amp; B<x id="2"/> <x id="3"/> times', body.text[1], "DeepL text") same("JA", body.target_lang, "DeepL language")
answer(request, 200, Json.encode({translations = {{text = '<x id="1"/>A &amp; B<x id="2"></x>を<x id="3" />回使う'}}}))
run(2)
same("<color=red>A & B</color>を3回使う", onScreen[1].text, "DeepL")

-- Google: plain text when nothing needs protecting, HTML otherwise; each service gets only its own key
Auto.Change("provider", "google") Auto.Change("googleKey", "gkey")
onScreen = {text("Fish & chips\nnow")}
run(4)
request, body = take()
same("https://translation.googleapis.com/language/translate/v2", request.url, "Google address")
same("gkey", request.headers["X-goog-api-key"], "Google key") same(nil, request.headers.Authorization, "other keys")
same("text", body.format, "format") same("Fish & chips\nnow", body.q[1], "plain text") same("ja", body.target, "Google language")
answer(request, 200, '{"data":{"translations":[{"translatedText":"魚 & 芋\\n今"}]}}')
run(2) same("魚 & 芋\n今", onScreen[1].text, "Google text")
onScreen = {text("Win <b>5</b> & go\nnow"), text("Plain <3")}
local before = Auto.Status().sent
run(4)
request, body = take()
same("html", body.format, "format")
same('Win <span translate="no" id="1">1</span><span translate="no" id="2">2</span><span translate="no" id="3">3</span> &amp; go<br>now', body.q[1], "HTML")
same("Plain &lt;" .. '<span translate="no" id="1">1</span>', body.q[2], "HTML")
same(before + utf8.len(body.q[1]) + utf8.len(body.q[2]), Auto.Status().sent, "markup is counted")
answer(request, 200, Json.encode({data = {translations = {
    {translatedText = '今 <br> <span id="1" translate="no">1</span><span translate="no" id="2">2</span><span translate="no" id="3">3</span>勝&#39;&amp;'},
    {translatedText = 'ただの&lt;<span translate="no" id="1">1</span>'}}}}))
run(2)
same("今\n<b>5</b>勝'&", onScreen[1].text, "Google HTML") same("ただの<3", onScreen[2].text, "Google HTML")

-- The five languages, with every service
local samples = {ja = "決定する", en = "Confirm it", ko = "확인", ["zh-CN"] = "确认开始", ["zh-TW"] = "確認開始"}
local regions = {ja = "jp", en = "en", ko = "kr", ["zh-CN"] = "cn", ["zh-TW"] = "tw"}
local deeplCodes = {ja = "JA", en = "EN-US", ko = "KO", ["zh-CN"] = "ZH-HANS", ["zh-TW"] = "ZH-HANT"}
local prompts = {ja = "Japanese", en = "English", ko = "Korean", ["zh-CN"] = "Simplified Chinese", ["zh-TW"] = "Traditional Chinese"}
Auto.Change("url", "https://ai.example/v1") Auto.Change("model", "m")
for id, sample in pairs(samples) do
    Auto.Change("target", id)
    same(regions[id], region.selected, id .. " region")
    for _, provider in ipairs(Auto.PROVIDERS) do
        Auto.Change("provider", provider)
        files[Auto.CachePath()] = nil
        Auto.Retry()
        local source = id == "en" and "はじめる" or "Start it"
        onScreen = {text(source)}
        run(4)
        request, body = take()
        if provider == "google" then
            same(id, body.target, "Google code")
            answer(request, 200, Json.encode({data = {translations = {{translatedText = sample}}}}))
        elseif provider == "deepl" then
            same(deeplCodes[id], body.target_lang, "DeepL code")
            answer(request, 200, Json.encode({translations = {{text = sample}}}))
        else
            assert(body.messages[1].content:find("into " .. prompts[id], 1, true), id)
            answer(request, 200, Json.encode({choices = {{message = {content = Json.encode({t1 = sample})}}}}))
        end
        run(12)
        same(sample, onScreen[1].text, id .. " with " .. provider)
        same(0, #requests, id .. " result is not sent again")
    end
end
Auto.Change("target", "ja") Auto.Change("provider", "deepl")

-- Errors: wait and try again, stop on a wrong key, stop at the limit, survive a lost answer
onScreen = {text("Network test")}
run(4) answer((take()), 503, "busy")
run(4) same(0, #requests, "waits") same("retrying", Auto.Status().text, "status")
run(20) answer((take()), 403, "denied for abc:fx")
run(200) same(0, #requests, "stopped") same("stopped_error", Auto.Status().text, "status")
assert(Auto.Status().detail:find("HTTP 403 denied for ***", 1, true) and not Auto.Status().detail:find("abc:fx", 1, true))
-- A connection that stays down does not end the session
Auto.Retry()
for _ = 1, 9 do
    for _ = 1, 4 * 600 + 8 do run(1) if requests[1] then break end end
    answer((take()), 503, "down")
end
same("retrying", Auto.Status().text, "still trying")
constructors = false
Auto.Retry()
run(4)
take() run(4 * 125 + 24)
request = take()
same("POST", request.method, "fallback method") assert(request.body, "fallback body")
answer(request, 200, '{"translations":[{"text":"通信テスト"}]}')
run(2) same("通信テスト", onScreen[1].text, "after a lost answer")
Auto.Change("limit", 5)
onScreen = {text("Too long for the limit")}
Auto.Retry() run(8)
same(0, #requests, "limit") same("stopped_limit", Auto.Status().text, "status")

-- System font
Auto.Change("limit", 1000) Auto.Change("font", true)
onScreen = {text("Network test")}
run(2)
same("Meiryo", onScreen[1].font, "font")
Auto.Change("enabled", false)
same("game", onScreen[1].font, "font restored")
same(true, Json.decode(prefs.AscNetAutoTranslate).font, "settings saved")

-- Settings saved before Google was the default
local current = rawget(_G, "XAscNetAutoTranslateState")
local function loaded(saved) prefs.AscNetAutoTranslate, current.settings = saved, nil return Auto.Settings() end
same("google", loaded('{"provider":"ai","url":"","model":"","key":""}').provider, "never set up")
same("ai", loaded('{"provider":"ai","url":"https://a/v1","model":"m","key":"k"}').provider, "AI in use")
local deepl = loaded('{"provider":"deepl","url":"","model":"","key":"d:fx"}')
same("deepl", deepl.provider, "DeepL in use") same("d:fx", deepl.deeplKey, "DeepL key") same("", deepl.key, "moved key")
same("ai", loaded('{"provider":"ai","googleKey":""}').provider, "chosen since")
print("ok")
