-- Runs Mods/language against stand-ins for the client. Args: mode, mod folder, data folder, client Lua folder ("").
local mode, mod, data, client = arg[1], arg[2], arg[3], arg[4]
local function readFile(path)
    local file = io.open(path, "rb")
    if not file then return nil end
    local bytes = file:read("a")
    file:close()
    return bytes
end
table.insert(package.searchers, 2, function(name)
    local paths = {mod .. "/" .. name .. ".lua"}
    if mode ~= "nodata" then table.insert(paths, 1, data .. "/" .. name .. ".lua") end
    if name:match("^XAscNet/Lang/") then paths = {mode ~= "nodata" and data .. "/" .. name .. ".lua" or "/nonexistent"} end
    if client ~= "" then table.insert(paths, client .. "/" .. name:gsub("^%w+/", string.lower) .. ".lua") end
    for _, path in ipairs(paths) do
        local source = readFile(path)
        if source then return assert(load((source:gsub("\r", "")), "@" .. path)) end
    end
    return "\n\tno client module " .. name
end)

local prefs = {AscNetRegionLanguage = mode ~= "off" and "jp" or nil}
local logged = {}
local function log(...) table.insert(logged, table.concat({...}, " ")) end
local source = {Plain = "Confirm", Args = "{0} of {1}", BadArgs = "Rank {0}", Lines = "one\\n two", Quote = "q", Kept = "Kept"}
local function format(text, ...)
    local args = table.pack(...)
    return (text:gsub("{(%d+)}", function(i)
        if tonumber(i) >= args.n then error("FormatException") end
        return tostring(args[i + 1])
    end))
end
CS = {
    UnityEngine = {
        Debug = {LogError = log},
        PlayerPrefs = {
            GetString = function(key) return prefs[key] or "" end,
            SetString = function(key, value) prefs[key] = value end, Save = function() end,
        },
    },
    XRemoteConfig = {UseNativePtrReader = false},
    XTextManager = {
        GetText = function(key, ...) return (format(source[key] or key, ...):gsub("\\n", "\n")) end,
        GetLuaText = function(key) return key end,
        GetCodeText = function(code) return "Error " .. code end,
        GetRpcExceptionCodeText = function(code) return "Rpc " .. code end,
        FormatString = format,
    },
    BinaryManager = {},
    XTableManager = {FileExists = function() return true end},
}
XMain = {}
local zero = {}
package.preload["XCommon/Fix"] = function()
    fix, fix2, fix3, fixquaternion = {zero = zero}, {zero = zero}, {zero = zero}, {identity = zero}
    FixExZero = zero
    return true
end

if client == "" then
    -- The readers' row shape: values by column position, names in a separate list, a read-only metatable.
    local function reader(pathField, namesField, rowMethod)
        local class = {}
        class.__index = class
        function class.New(path, names, rows) return setmetatable({[pathField] = path, [namesField] = names, rows = rows}, class) end
        local function copy(row)
            local new = {}
            for i, v in pairs(row) do
                if type(v) == "table" then local list = {} for k, x in pairs(v) do list[k] = x end v = list end
                new[i] = v
            end
            return setmetatable(new, {__newindex = function() error("readonly") end, __metatable = "readonly table"})
        end
        function class:ReadAllContent()
            local all = {}
            for _, row in ipairs(self.rows) do all[row[1]] = copy(row) end
            return all
        end
        class[rowMethod] = function(self, index) return copy(self.rows[index]) end
        return class
    end
    package.preload["Binary/BinaryTable"] = function() return reader("FilePath", "colNames", "ReadElementInner") end
    package.preload["Binary/BinaryPackItem"] = function() return reader("_TabName", "_ColNames", "ReadSingleRow") end
else
    XLog = {Error = function(...) error(table.concat({...}, " "), 2) end, Warning = log}
    XTableManager = setmetatable({}, {__index = function() return function() end end})
    -- The client's own class function, without its debug-only parts.
    XMain.IsEditorDebug = false
    require("XCommon/XClass")
end

local RegionLang = require("XAscNet/XAscNetRegionLang")
local GetText = CS.XTextManager.GetText -- what game modules keep a local copy of
local function same(expected, actual, what)
    if expected ~= actual then
        error(("%s: expected %q, got %q\n%s"):format(what, tostring(expected), tostring(actual), table.concat(logged, "\n")), 2)
    end
end

if mode ~= "run" then
    same("Confirm", GetText("Plain"), "text without a language")
    same("off", RegionLang.Active(), "active")
    if mode == "off" then
        assert(RegionLang.Select("jp") and RegionLang.Selected() == "jp" and RegionLang.Active() == "off")
        assert(RegionLang.Select("kr") and RegionLang.Selected() == "off", "a language without data is off")
    end
    same(0, #logged, "errors")
    print("ok " .. mode)
    return
end

same("決定", GetText("Plain"), "plain text")
same("BのA", GetText("Args", "A", "B"), "arguments")
same("Rank 5", GetText("BadArgs", 5), "text whose arguments do not fit keeps the original")
same("一\n二", GetText("Lines"), "line breaks follow the client")
same('a"b\\c', GetText("Quote"), "quoting")
same("Kept", GetText("Kept"), "untranslated text")
assert(RegionLang.IsShown("決定") and RegionLang.IsShown("BのA") and not RegionLang.IsShown("Kept"))
same("エラー", CS.XTextManager.GetCodeText(7), "error code")
same("Error 8", CS.XTextManager.GetCodeText(8), "untranslated error code")

if client == "" then
    local names = {"Id", "Name", "StarDesc", "Params"}
    local rows = {{1, "Sword", {"Win", "Fast"}, {"7", [3] = "Hello"}}, {200, "Shield", {"Win"}, {[2] = "Lee", [3] = "Bye"}}, {3, "Only here"}}
    for _, class in ipairs({require("Binary/BinaryTable"), require("Binary/BinaryPackItem")}) do
        local method = class.ReadSingleRow and "ReadSingleRow" or "ReadElementInner"
        local item = class.New("Share/Item/Item.tab", names, rows)
        same("盾", item[method](item, 2)[2], "single row")
        same("剣", item:ReadAllContent()[1][2], "all rows")
        same("Only here", item:ReadAllContent()[3][2], "row without a translation")
        local stage = class.New("Share/Fuben/Stage.tab", {"StageId", "Name", "StarDesc", "Params"}, rows):ReadAllContent()
        same("速い", stage[1][3][2], "list")
        same("Win", stage[200][3][1], "list of another length keeps the original")
        local movie = class.New("Client/Movie/Movies/MovieX.tab", names, rows):ReadAllContent()
        same("こんにちは", movie[1][4][3], "story text")
        same("7", movie[1][4][1], "story parameter")
        same("リー", movie[200][4][2], "speaker")
        same("Sword", class.New("Share/Other.tab", names, rows):ReadAllContent()[1][2], "other table")
    end
else
    local BinaryTable = require("Binary/BinaryTable")
    require("Binary/ReaderPool")
    for path, name in pairs({["Share/Item/Item.tab"] = "item", ["Share/Item/item.tab"] = "item_pool", ["Share/Fuben/Stage.tab"] = "stage"}) do
        local key = name == "stage" and "StageId" or "Id"
        local function open()
            local handle = BinaryTable.ReadHandle(path)
            handle.InitBinary = function(self)
                if self.m_initialized then return end
                self.Bytes = readFile(data .. "/" .. name .. ".bytes")
                self.Length = #self.Bytes
                return self:Init()
            end
            return handle
        end
        local one = open()
        local row = one:Get(200)
        same("盾", row.Name, path .. " by id")
        same("Assets/b.png", row.Icon, path .. " icon")
        same("Win", row.StarDesc[1], path .. " list of another length or table without one")
        local all = open():ReadAllContent(key, true)
        same("剣", all[1].Name, path .. " all rows")
        same("Only here", all[3].Name, path .. " untranslated")
        same("Hello", all[1].Params[3], path .. " other column")
        if name == "stage" then same("速い", all[1].StarDesc[2], "list") end
    end
end
local stats = RegionLang.Stats()
assert(stats.text > 0 and stats.rows > 0 and stats.failed == 0, table.concat(logged, "\n"))
print("ok run")
