-- Arena Forge: native PGR-styled custom multi-wave & dual-boss encounter composer with share codes.
-- Built on the client's Settings screen (UiSet.prefab) and component prefabs so it matches PGR's native UI styling
-- across editions. Communicates with AscNet.GameServer via /arenaforge chat commands and opens UiBattleRoleRoom directly.
local U = CS.UnityEngine
local UI = U.UI
local Forge = {}

local UI_NAME = "UiArenaForge"
local PREFAB_SET = "Assets/Product/Ui/Prefab/UiSet.prefab"
local PREFAB_OTHER = "Assets/Product/Ui/ComponentPrefab/Set/PanelOtherPC.prefab"
local PREFAB_NUMBER = "Assets/Product/Ui/Prefab/UiSetNumber.prefab"
local OTHER_ROWS = "SView /Viewport/PanelContent/"

local STAGE_MIN = 30162552
local STAGE_MAX = 30162562
local BUFF_MAX = 6
local MAX_WAVES = 3
local MAX_WAVE_ENEMIES = 8
local MAX_LEVEL = 2000
local MAX_HP = 500000000
local DEFAULT_HP = 5000000
local SEARCH_LIMIT = 8
local LOG_LINES = 3
local FEEDBACK_SENDER = 88001 -- ChatModule.BuildCommandFeedback
local TIMEOUT_SECONDS = 8

-- Hot reload re-runs this chunk: state, registered class delegation, templates, and chat wrapper survive in _G.
local state = rawget(_G, "XAscNetArenaForgeState")
if not state or not state.impl then
    state = {
        res = {},
        tpl = {},
        impl = {},
        replies = {},
        catalog = nil,
        catalogById = nil,
        stageNames = nil,
        stageId = STAGE_MIN,
        atkLevel = 0,
        hpLevel = 0,
        waves = {{}, {}, {}},
        form = {wave = 1, npcId = "", level = "100", hp = tostring(DEFAULT_HP), count = 1, search = ""},
        importCode = "",
        cmdPending = nil,
        cmdWrapper = nil,
        activeTab = 1,
    }
    rawset(_G, "XAscNetArenaForgeState", state)
end
local Ui = state.impl

local function trim(value)
    return (tostring(value or ""):match("^%s*(.-)%s*$"))
end

local function parseInt(value)
    local text = trim(value)
    if not text:match("^%d+$") then return nil end
    return math.floor(tonumber(text))
end

local function formatNumber(n)
    local s = tostring(math.floor(tonumber(n) or 0))
    local out = s:reverse():gsub("(%d%d%d)", "%1,"):reverse()
    return (out:gsub("^,", ""))
end

local function waveEnemyCount(wave)
    local total = 0
    for _, entry in ipairs(wave) do
        total = total + (entry.count or 1)
    end
    return total
end

local function totalEnemyCount()
    local total, activeWaves = 0, 0
    for w = 1, MAX_WAVES do
        local c = waveEnemyCount(state.waves[w])
        if c > 0 then
            total = total + c
            activeWaves = activeWaves + 1
        end
    end
    return total, activeWaves
end

--region Replies & Commands
local function renderLog(ui)
    if not ui or XTool.UObjIsNil(ui.ReplyLog) then return end
    local lines = {}
    for i = #state.replies, math.max(1, #state.replies - LOG_LINES + 1), -1 do
        local reply = state.replies[i]
        local text = (reply.text:gsub("%s*\n%s*", "  "))
        local color = reply.error and "#8A1212" or (i == #state.replies and "#000000" or "#333333")
        lines[#lines + 1] = "<color=" .. color .. ">" .. text .. "</color>"
    end
    ui.ReplyLog.text = #lines > 0 and table.concat(lines, "\n") or "No server replies yet."
end

local function addLog(text, isError)
    table.insert(state.replies, {text = tostring(text or ""), error = isError == true})
    renderLog(state.ui)
end

local function showToast(text, isError)
    local manager = rawget(_G, "XUiManager")
    if manager then
        local show = isError and manager.TipError or manager.TipMsg
        if show then pcall(show, text) end
    end
end

local function showReply(text, isError)
    addLog(text, isError)
    showToast(text, isError)
end

local function installChatListener(chat)
    if chat.NotifyChatMessage == state.cmdWrapper then return end
    local inner = chat.NotifyChatMessage
    state.cmdWrapper = function(message, ...)
        local pending = state.cmdPending
        if pending and type(message) == "table" and message.SenderId == FEEDBACK_SENDER then
            state.cmdPending = nil
            pending.callback(tostring(message.Content or ""), false)
        end
        return inner(message, ...)
    end
    chat.NotifyChatMessage = state.cmdWrapper
end

local function isErrorReply(text)
    local lower = trim(text):lower()
    return lower == ""
        or lower:match("^error")
        or lower:match("^invalid")
        or lower:match("^unknown")
        or lower:match("^usage")
        or lower:match("^failed")
        or lower:match("^cannot")
        or lower:match("^missing")
end

local function sendCommand(line, callback)
    local data = rawget(_G, "XDataCenter")
    local chat = data and data.ChatManager
    local player = rawget(_G, "XPlayer")
    if not (chat and chat.SendChat and player and player.Id) then
        local msg = "Chat service is not ready (log in first)."
        if callback then callback(msg, true) else showReply(msg, true) end
        return false
    end
    installChatListener(chat)
    addLog("Sending /" .. line, false)
    local pending = {callback = callback or showReply}
    state.cmdPending = pending
    chat.SendChat({
        ChannelType = ChatChannelType.World,
        MsgType = ChatMsgType.Normal,
        Content = "/" .. line,
        TargetIds = {player.Id},
    })
    local scheduler = rawget(_G, "XScheduleManager")
    if scheduler and scheduler.ScheduleOnce then
        scheduler.ScheduleOnce(function()
            if state.cmdPending == pending then
                state.cmdPending = nil
                pending.callback("Timed out waiting for server reply.", true)
            end
        end, TIMEOUT_SECONDS * (scheduler.SECOND or 1000))
    end
    return true
end
--endregion

--region Dynamic Boss & Enemy Catalog
local function getStageName(stageId)
    local mvca = rawget(_G, "XMVCA")
    local fuben = mvca and mvca.XFuben
    if fuben and fuben.GetStageName then
        local ok, name = pcall(fuben.GetStageName, fuben, stageId)
        if ok and type(name) == "string" then
            local clean = trim(name)
            if clean ~= "" then return clean end
        end
    end
    return nil
end

local function extractLabel(raw)
    if type(raw) == "string" then return trim(raw) end
    if type(raw) == "table" then
        local parts = {}
        for _, v in ipairs(raw) do
            local s = trim(v)
            if s ~= "" then parts[#parts + 1] = s end
        end
        return table.concat(parts, "/")
    end
    return ""
end

local function ensureCatalog()
    if state.catalog then return state.catalog end
    local byId = {}
    local tableMgr = rawget(_G, "XTableManager")
    local xtable = rawget(_G, "XTable")

    -- 1. SimulateTrainMonster.tab: localized boss names via StageId + NpcId/NpcLevel arrays.
    if tableMgr and xtable and xtable.XTableSimulateTrainMonster then
        local ok, rows = pcall(tableMgr.ReadByIntKey,
            "Share/Fuben/SimulateTrain/SimulateTrainMonster.tab",
            xtable.XTableSimulateTrainMonster, "Id")
        if ok and type(rows) == "table" then
            for id, row in pairs(rows) do
                local stageLabel = row.StageId and getStageName(row.StageId) or nil
                local fallbackName = "Boss #" .. tostring(id)
                local name = stageLabel or fallbackName
                local npcIds = type(row.NpcId) == "table" and row.NpcId or {row.NpcId}
                local npcLevels = type(row.NpcLevel) == "table" and row.NpcLevel or {row.NpcLevel}
                for idx, rawNpcId in ipairs(npcIds) do
                    local npcId = tonumber(rawNpcId)
                    if npcId and npcId > 0 then
                        npcId = math.floor(npcId)
                        local lv = math.floor(tonumber(npcLevels[idx]) or tonumber(npcLevels[1]) or 100)
                        if lv < 1 then lv = 100 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
                        local existing = byId[npcId]
                        if not existing or lv > existing.level then
                            byId[npcId] = {
                                npcId = npcId,
                                name = name,
                                level = lv,
                                hp = DEFAULT_HP,
                                hasTableHp = false,
                                label = "BOSS",
                                isBoss = true,
                            }
                        end
                    end
                end
            end
        else
            local log = rawget(_G, "XLog")
            if log then log.Warning("[ArenaForge] SimulateTrainMonster load failed: " .. tostring(rows)) end
        end
    end

    -- 2. ReformEnemyTarget.tab: Name, NpcId, Level, Hp, Label.
    if tableMgr and xtable and xtable.XTableReformEnemyTarget then
        local ok, rows = pcall(tableMgr.ReadByIntKey,
            "Share/Fuben/Reform/ReformEnemyTarget.tab",
            xtable.XTableReformEnemyTarget, "Id")
        if ok and type(rows) == "table" then
            for _, row in pairs(rows) do
                local npcId = tonumber(row.NpcId)
                if npcId and npcId > 0 then
                    npcId = math.floor(npcId)
                    local name = trim(row.Name)
                    local lv = math.floor(tonumber(row.Level) or 100)
                    if lv < 1 then lv = 100 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
                    local rawHp = math.floor(tonumber(row.Hp) or 0)
                    local hp = rawHp > 0 and math.min(rawHp, MAX_HP) or DEFAULT_HP
                    local label = extractLabel(row.Label)
                    local isBoss = label:upper():find("BOSS", 1, true) ~= nil
                    local existing = byId[npcId]
                    if not existing then
                        byId[npcId] = {
                            npcId = npcId,
                            name = name ~= "" and name or ("Enemy #" .. tostring(npcId)),
                            level = lv,
                            hp = hp,
                            hasTableHp = rawHp > 0,
                            label = label,
                            isBoss = isBoss,
                        }
                    else
                        if rawHp > 0 and not existing.hasTableHp then
                            existing.hp = math.min(rawHp, MAX_HP)
                            existing.hasTableHp = true
                        end
                        if name ~= "" and existing.name:match("^Boss #") then
                            existing.name = name
                        end
                        if isBoss then existing.isBoss = true end
                        if existing.label == "" and label ~= "" then existing.label = label end
                    end
                end
            end
        else
            local log = rawget(_G, "XLog")
            if log then log.Warning("[ArenaForge] ReformEnemyTarget load failed: " .. tostring(rows)) end
        end
    end

    local list = {}
    for _, entry in pairs(byId) do
        entry.key = (entry.name .. " " .. entry.label .. " " .. tostring(entry.npcId)):lower()
        list[#list + 1] = entry
    end
    table.sort(list, function(a, b)
        if a.isBoss ~= b.isBoss then return a.isBoss end
        local an, bn = a.name:lower(), b.name:lower()
        if an ~= bn then return an < bn end
        return a.npcId < b.npcId
    end)

    state.catalog = list
    state.catalogById = byId
    return list
end

local function searchCatalog(query)
    local catalog = ensureCatalog()
    local text = trim(query):lower()
    local found = {}
    if text == "" then
        for i = 1, math.min(SEARCH_LIMIT, #catalog) do
            found[#found + 1] = catalog[i]
        end
        return found
    end
    local exactId = tonumber(text:match("^%d+$"))
    for _, entry in ipairs(catalog) do
        if not exactId and #found >= SEARCH_LIMIT then break end
        if exactId and entry.npcId == exactId then
            table.insert(found, 1, entry)
        elseif #found < SEARCH_LIMIT and entry.key:find(text, 1, true) then
            found[#found + 1] = entry
        end
    end
    while #found > SEARCH_LIMIT do found[#found] = nil end
    return found
end

local function resolveNpcName(npcId)
    ensureCatalog()
    local entry = state.catalogById and state.catalogById[npcId]
    return entry and entry.name or ("Npc #" .. tostring(npcId))
end

local function ensureStageOptions()
    if state.stageNames then return state.stageNames end
    local options = {}
    for id = STAGE_MIN, STAGE_MAX do
        local name = getStageName(id)
        options[#options + 1] = {
            id = id,
            label = name and (tostring(id) .. " - " .. name) or ("Arena " .. tostring(id)),
        }
    end
    state.stageNames = options
    return options
end
--endregion

--region Share Code Codec
local function formatShareCode()
    local waveParts = {}
    local outIdx = 0
    for w = 1, MAX_WAVES do
        local wave = state.waves[w]
        if #wave > 0 then
            local total = waveEnemyCount(wave)
            if total > MAX_WAVE_ENEMIES then
                return nil, string.format("Wave %d exceeds %d enemies.", w, MAX_WAVE_ENEMIES)
            end
            outIdx = outIdx + 1
            local items = {}
            for _, entry in ipairs(wave) do
                if (entry.count or 1) > 1 then
                    items[#items + 1] = string.format("%d@%dx%d*%d", entry.npcId, entry.level, entry.hp, entry.count)
                else
                    items[#items + 1] = string.format("%d@%dx%d", entry.npcId, entry.level, entry.hp)
                end
            end
            waveParts[#waveParts + 1] = string.format("w%d=%s", outIdx, table.concat(items, ","))
        end
    end
    if #waveParts == 0 then
        return nil, "Add at least one enemy to a wave first."
    end
    return string.format("AF1:%d:a%d:h%d:%s", state.stageId, state.atkLevel, state.hpLevel, table.concat(waveParts, ";"))
end

local function parseShareCode(raw)
    local code = trim(raw)
    local sStage, sAtk, sHp, body = code:match("^AF1:(%d+):a(%d+):h(%d+):(.+)$")
    if not sStage then
        return nil, "Invalid format. Expected AF1:<stageId>:a<0-6>:h<0-6>:w1=..."
    end
    local stageId, atkLevel, hpLevel = tonumber(sStage), tonumber(sAtk), tonumber(sHp)
    if stageId < STAGE_MIN or stageId > STAGE_MAX then
        return nil, string.format("StageId must be between %d and %d.", STAGE_MIN, STAGE_MAX)
    end
    if atkLevel < 0 or atkLevel > BUFF_MAX or hpLevel < 0 or hpLevel > BUFF_MAX then
        return nil, "ATK and HP buffs must be between 0 and 6."
    end
    local waves = {{}, {}, {}}
    local seen = {}
    local nonEmpty = 0
    for segment in (body .. ";"):gmatch("([^;]*);") do
        if segment ~= "" then
            local wStr, entriesStr = segment:match("^w([1-3])=(.+)$")
            if not wStr then
                return nil, "Invalid wave segment: " .. segment
            end
            local wIdx = tonumber(wStr)
            if seen[wIdx] then
                return nil, "Duplicate wave w" .. wStr
            end
            seen[wIdx] = true
            local waveTotal = 0
            for item in (entriesStr .. ","):gmatch("([^,]*),") do
                if item == "" then return nil, "Empty enemy entry in w" .. wStr end
                local nStr, lStr, hStr, cStr = item:match("^(%d+)@(%d+)x(%d+)%*(%d+)$")
                if not nStr then
                    nStr, lStr, hStr = item:match("^(%d+)@(%d+)x(%d+)$")
                    cStr = "1"
                end
                if not nStr then
                    return nil, "Invalid enemy entry: " .. item
                end
                local npcId, lv, hp, cnt = tonumber(nStr), tonumber(lStr), tonumber(hStr), tonumber(cStr)
                if npcId < 1 then return nil, "NpcId must be > 0." end
                if lv < 1 or lv > MAX_LEVEL then return nil, "Level must be 1.." .. MAX_LEVEL end
                if hp < 1 or hp > MAX_HP then return nil, "HP must be 1.." .. MAX_HP end
                if cnt < 1 or cnt > MAX_WAVE_ENEMIES then return nil, "Count must be 1.." .. MAX_WAVE_ENEMIES end
                waveTotal = waveTotal + cnt
                if waveTotal > MAX_WAVE_ENEMIES then
                    return nil, string.format("Wave %d exceeds %d total enemies.", wIdx, MAX_WAVE_ENEMIES)
                end
                table.insert(waves[wIdx], {npcId = npcId, level = lv, hp = hp, count = cnt})
            end
            if waveTotal > 0 then nonEmpty = nonEmpty + 1 end
        end
    end
    if nonEmpty < 1 or nonEmpty > MAX_WAVES then
        return nil, "Share code must contain 1 to 3 non-empty waves."
    end
    return {stageId = stageId, atkLevel = atkLevel, hpLevel = hpLevel, waves = waves}
end
--endregion

--region Dynamic Presets
local function buildPresets()
    local catalog = ensureCatalog()
    local bosses, mobs = {}, {}
    local seenBossName, seenMobName = {}, {}
    for _, entry in ipairs(catalog) do
        local nameKey = entry.name:lower()
        if entry.isBoss then
            if not seenBossName[nameKey] then
                seenBossName[nameKey] = true
                bosses[#bosses + 1] = entry
            end
        else
            if not seenMobName[nameKey] then
                seenMobName[nameKey] = true
                mobs[#mobs + 1] = entry
            end
        end
    end
    if #bosses < 4 then
        for _, entry in ipairs(catalog) do
            if #bosses >= 4 then break end
            bosses[#bosses + 1] = entry
        end
    end
    if #mobs < 3 then
        for _, entry in ipairs(catalog) do
            if #mobs >= 3 then break end
            mobs[#mobs + 1] = entry
        end
    end
    if #bosses == 0 then return {} end

    local function pick(list, idx)
        return list[((idx - 1) % #list) + 1]
    end
    local function entryOf(e, count)
        return {npcId = e.npcId, level = e.level, hp = e.hp, count = count or 1}
    end

    local b1, b2, b3, b4 = pick(bosses, 1), pick(bosses, 2), pick(bosses, 3), pick(bosses, 4)
    local m1, m2, m3 = pick(mobs, 1), pick(mobs, 2), pick(mobs, 3)

    return {
        {
            name = "Dual Boss Clash",
            desc = string.format("Wave 1: %s + %s (ATK +2, HP +2)", b1.name, b2.name),
            atkLevel = 2,
            hpLevel = 2,
            waves = {
                {entryOf(b1, 1), entryOf(b2, 1)},
                {},
                {},
            },
        },
        {
            name = "3-Wave Boss Gauntlet",
            desc = string.format("W1: %s  |  W2: %s  |  W3: %s + %s (ATK +3, HP +3)", b1.name, b2.name, b3.name, b4.name),
            atkLevel = 3,
            hpLevel = 3,
            waves = {
                {entryOf(b1, 1)},
                {entryOf(b2, 1)},
                {entryOf(b3, 1), entryOf(b4, 1)},
            },
        },
        {
            name = "Swarm Stress Test",
            desc = string.format("W1: 4x %s + 4x %s  |  W2: 3x %s + %s  |  W3: 2x %s (ATK +1, HP +1)",
                m1.name, m2.name, m3.name, b1.name, b2.name),
            atkLevel = 1,
            hpLevel = 1,
            waves = {
                {entryOf(m1, 4), entryOf(m2, 4)},
                {entryOf(m3, 3), entryOf(b1, 1)},
                {entryOf(b2, 2)},
            },
        },
    }
end
--endregion

--region Prefab Parts & UI Builders
local function asset(url)
    if not state.res[url] then state.res[url] = CS.XResourceManager.Load(url) end
    return state.res[url].Asset.transform
end

local function template(name, url, path)
    if XTool.UObjIsNil(state.tpl[name]) then
        local found = asset(url):Find(path)
        assert(found, "Arena Forge: game prefab part missing: " .. url .. " / " .. path)
        state.tpl[name] = found.gameObject
    end
    return state.tpl[name]
end

local function clone(name, parent)
    local go = U.Object.Instantiate(state.tpl[name], parent)
    go:SetActive(true)
    return go
end

local function loadTemplates()
    template("label", PREFAB_OTHER, OTHER_ROWS .. "LoadingSet/Label")
    template("block", PREFAB_OTHER, OTHER_ROWS .. "LoadingSet/DescriptionType1/Image")
    template("rule", PREFAB_OTHER, "Biaoti/Image")
    template("select", XUiConfigs.GetComponentUrl("UiSetPanelGraphicsSetPC"), "Jiemian/Shezhi/Array/TGroupResolution/DrdSort")
    template("input", PREFAB_NUMBER, "SafeAreaContentPane/InputField")
    template("btnBlack", PREFAB_SET, "SafeAreaContentPane/PanelMainSet/BtnRightDown/BtnSave")
end

local function object(name, parent)
    local go = U.GameObject(name)
    local rect = go:AddComponent(typeof(U.RectTransform))
    rect:SetParent(parent, false)
    return go, rect
end

local function layoutElement(go, width, height, flexible)
    local layout = go:GetComponent(typeof(UI.LayoutElement)) or go:AddComponent(typeof(UI.LayoutElement))
    if width then layout.minWidth, layout.preferredWidth = width, width end
    if height then layout.minHeight, layout.preferredHeight = height, height end
    layout.flexibleWidth = flexible or 0
    layout.flexibleHeight = 0
    return layout
end

local function group(go, vertical, spacing, left, top, right, bottom)
    local component = go:AddComponent(vertical and typeof(UI.VerticalLayoutGroup) or typeof(UI.HorizontalLayoutGroup))
    component.spacing = spacing or 0
    component.padding = U.RectOffset(left or 0, right or left or 0, top or 0, bottom or top or 0)
    component.childControlWidth, component.childControlHeight = true, true
    component.childForceExpandWidth, component.childForceExpandHeight = false, false
    return component
end

local function clearChildren(parent)
    for i = parent.childCount - 1, 0, -1 do
        local child = parent:GetChild(i).gameObject
        child:SetActive(false)
        U.Object.Destroy(child)
    end
end

local function words(parent, value, size, color)
    local go = clone("label", parent)
    local text = go:GetComponent(typeof(UI.Text))
    text.fontSize = size
    text.color = color or text.color
    text.horizontalOverflow = U.HorizontalWrapMode.Wrap
    text.verticalOverflow = U.VerticalWrapMode.Overflow
    text.alignment = U.TextAnchor.MiddleLeft
    text.raycastTarget = false
    text.supportRichText = true
    text.text = value
    local fitter = go:GetComponent(typeof(UI.ContentSizeFitter))
    if fitter then fitter.enabled = false end
    return text
end

local function button(parent, label, callback)
    local go = clone("btnBlack", parent)
    local component = go:GetComponent(typeof(CS.XUiComponent.XUiButton))
    component:SetNameByGroup(0, label)
    component.CallBack = callback
    local texts = go:GetComponentsInChildren(typeof(UI.Text), true)
    for t = 0, texts.Length - 1 do
        texts[t].resizeTextForBestFit = true
        texts[t].resizeTextMinSize = 18
        texts[t].resizeTextMaxSize = texts[t].fontSize
    end
    layoutElement(go, 364, 101)
    return component
end

local function smallButton(parent, label, width, color, callback)
    local go, rect = object("SmallBtn", parent)
    go:AddComponent(typeof(UI.Image)).color = color or U.Color(0.18, 0.18, 0.18, 1)
    layoutElement(go, width or 130, 56)
    group(go, true, 0, 12, 8, 12, 8).childForceExpandWidth = true
    local txt = words(rect, label, 24, U.Color(1, 1, 1, 1))
    txt.alignment = U.TextAnchor.MiddleCenter
    go:AddComponent(typeof(UI.Button)).onClick:AddListener(callback)
    return go
end

local function addCard(content, name, title, subtitle)
    local go, rect = object(name, content)
    local back = clone("block", rect)
    back:AddComponent(typeof(UI.LayoutElement)).ignoreLayout = true
    back.transform:SetAsFirstSibling()
    local stretch = back:GetComponent(typeof(U.RectTransform))
    stretch.anchorMin, stretch.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    stretch.offsetMin, stretch.offsetMax = U.Vector2.zero, U.Vector2.zero
    group(go, true, 0).childForceExpandWidth = true

    local head, headRect = object("Head", rect)
    head:AddComponent(typeof(UI.Image)).color = U.Color(0, 0, 0, 1)
    group(head, true, 4, 28, 14).childForceExpandWidth = true
    words(headRect, title, 36, U.Color(1, 1, 1, 1))
    if subtitle and subtitle ~= "" then
        words(headRect, subtitle, 24, U.Color(0.85, 0.85, 0.85, 1))
    end
    return rect
end

local function addRule(card)
    local rule = clone("rule", card)
    layoutElement(rule, nil, 2)
end

local function addFieldCell(parent, labelText, width, flexible)
    local go, rect = object("Field", parent)
    group(go, true, 4).childForceExpandWidth = true
    layoutElement(go, width, nil, flexible or 0)
    local label = words(rect, labelText, 22, U.Color(0.2, 0.2, 0.2, 1))
    label.alignment = U.TextAnchor.LowerLeft
    layoutElement(label.gameObject, nil, 36)
    return rect
end

local function addInputField(parent, labelText, width, flexible, opts)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("input", rect)
    layoutElement(go, nil, 72)
    local input = go:GetComponent(typeof(UI.InputField))
    input.contentType = opts.numeric and UI.InputField.ContentType.IntegerNumber or UI.InputField.ContentType.Standard
    input.characterLimit = opts.limit or 40
    local placeholder = input.placeholder:GetComponent(typeof(UI.Text))
    placeholder.fontSize = 24
    placeholder.text = opts.placeholder or ""
    input.text = tostring(opts.value or "")
    if opts.onChange then
        input.onValueChanged:AddListener(opts.onChange)
    end
    return input
end

local function addDropdown(parent, labelText, width, flexible, items, selectedValue, onSelect)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("select", rect)
    layoutElement(go, nil, 82)
    local dropdown = go:GetComponent(typeof(UI.Dropdown))
    dropdown.onValueChanged:RemoveAllListeners()
    dropdown:ClearOptions()
    local selectedIdx = 0
    for i, item in ipairs(items) do
        local option = UI.Dropdown.OptionData()
        option.text = item.label
        dropdown.options:Add(option)
        if item.value == selectedValue then selectedIdx = i - 1 end
    end
    dropdown.value = selectedIdx
    dropdown:RefreshShownValue()
    dropdown.onValueChanged:AddListener(function(index)
        local chosen = items[index + 1]
        if chosen and onSelect then onSelect(chosen.value) end
    end)
    local caption = dropdown.captionText
    local face = caption.rectTransform
    face.anchorMin, face.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    face.offsetMin, face.offsetMax = U.Vector2(16, 0), U.Vector2(-56, 0)
    caption.resizeTextForBestFit = true
    caption.resizeTextMinSize = 16
    caption.resizeTextMaxSize = caption.fontSize
    return dropdown
end
--endregion

--region Tab 1: Waves
local function buildWavesTab(self)
    local catalog = ensureCatalog()
    local inputs = {}

    -- Card 1: Searchable Boss/Enemy Catalog
    local searchCard = addCard(self.Content, "CatalogCard", "Boss & Enemy Catalog",
        string.format("%d entries loaded from game tables. Click a match to fill NpcId, Level, and HP.", #catalog))
    local searchRow, searchRect = object("SearchRow", searchCard)
    group(searchRow, false, 20, 28, 14).childForceExpandWidth = true
    local matchesGo, matchesRect = object("Matches", searchCard)
    group(matchesGo, true, 6, 28, 0, 28, 16).childForceExpandWidth = true

    local function renderMatches(query)
        clearChildren(matchesRect)
        local found = searchCatalog(query)
        if #found == 0 then
            local emptyGo, emptyRect = object("NoMatch", matchesRect)
            emptyGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
            group(emptyGo, true, 0, 14, 8, 14, 8).childForceExpandWidth = true
            words(emptyRect, "No matching bosses or enemies.", 24, U.Color(0.35, 0.35, 0.35, 1))
        else
            for _, entry in ipairs(found) do
                local rowGo, rowRect = object("Match", matchesRect)
                rowGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
                group(rowGo, true, 0, 14, 8, 14, 8).childForceExpandWidth = true
                local tag = entry.label ~= "" and ("  [" .. entry.label .. "]") or ""
                local line = string.format("%s (#%d | Lv.%d)  <color=#555555>HP %s%s</color>",
                    entry.name, entry.npcId, entry.level, formatNumber(entry.hp), tag)
                words(rowRect, line, 24, U.Color(0.1, 0.1, 0.1, 1))
                rowGo:AddComponent(typeof(UI.Button)).onClick:AddListener(function()
                    state.form.npcId = tostring(entry.npcId)
                    state.form.level = tostring(entry.level)
                    state.form.hp = tostring(entry.hp)
                    if inputs.npcId then inputs.npcId.text = state.form.npcId end
                    if inputs.level then inputs.level.text = state.form.level end
                    if inputs.hp then inputs.hp.text = state.form.hp end
                    showToast(string.format("Selected %s (#%d)", entry.name, entry.npcId), false)
                end)
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    addInputField(searchRect, "Search Catalog", 600, 1, {
        numeric = false,
        limit = 60,
        placeholder = "Filter by boss/enemy name, BOSS/Elite, or NpcId...",
        value = state.form.search,
        onChange = function(value)
            state.form.search = value
            renderMatches(value)
        end,
    })
    renderMatches(state.form.search)

    -- Card 2: Wave Entry Composer
    local addCardRect = addCard(self.Content, "AddEntryCard", "Add Enemy to Wave",
        "Compose up to 3 waves with 1-8 total enemies per wave (multi-boss supported).")
    local fieldsRow, fieldsRect = object("FieldsRow", addCardRect)
    group(fieldsRow, false, 18, 28, 14).childAlignment = U.TextAnchor.MiddleLeft

    addDropdown(fieldsRect, "Wave", 150, 0, {
        {label = "Wave 1", value = 1},
        {label = "Wave 2", value = 2},
        {label = "Wave 3", value = 3},
    }, state.form.wave, function(v) state.form.wave = v end)

    inputs.npcId = addInputField(fieldsRect, "NpcId", 210, 0, {
        numeric = true, limit = 10, placeholder = "NpcId", value = state.form.npcId,
        onChange = function(v) state.form.npcId = v end,
    })
    inputs.level = addInputField(fieldsRect, "Level (1-2000)", 200, 0, {
        numeric = true, limit = 5, placeholder = "100", value = state.form.level,
        onChange = function(v) state.form.level = v end,
    })
    inputs.hp = addInputField(fieldsRect, "HP (1-500M)", 260, 0, {
        numeric = true, limit = 10, placeholder = tostring(DEFAULT_HP), value = state.form.hp,
        onChange = function(v) state.form.hp = v end,
    })

    local countOpts = {}
    for c = 1, MAX_WAVE_ENEMIES do countOpts[#countOpts + 1] = {label = tostring(c), value = c} end
    addDropdown(fieldsRect, "Count", 150, 0, countOpts, state.form.count, function(v) state.form.count = v end)

    local btnRow, btnRect = object("AddBtnRow", addCardRect)
    group(btnRow, false, 20, 28, 12).childAlignment = U.TextAnchor.MiddleLeft
    layoutElement(object("Spacer", btnRect), 0, 0, 1)
    button(btnRect, "Add to Wave", function()
        local npcId = parseInt(state.form.npcId)
        local lv = parseInt(state.form.level)
        local hp = parseInt(state.form.hp)
        local w = state.form.wave or 1
        local cnt = state.form.count or 1
        if not npcId or npcId < 1 then
            showReply("Enter or pick a valid NpcId (> 0).", true)
            return
        end
        if not lv or lv < 1 or lv > MAX_LEVEL then
            showReply("Level must be between 1 and " .. MAX_LEVEL .. ".", true)
            return
        end
        if not hp or hp < 1 or hp > MAX_HP then
            showReply("HP must be between 1 and " .. formatNumber(MAX_HP) .. ".", true)
            return
        end
        local currentCount = waveEnemyCount(state.waves[w])
        if currentCount + cnt > MAX_WAVE_ENEMIES then
            showReply(string.format("Wave %d already has %d/%d enemies.", w, currentCount, MAX_WAVE_ENEMIES), true)
            return
        end
        table.insert(state.waves[w], {npcId = npcId, level = lv, hp = hp, count = cnt})
        showToast(string.format("Added %dx %s to Wave %d.", cnt, resolveNpcName(npcId), w), false)
        self:ShowTab(1)
    end)

    -- Card 3: Current Encounter Summary
    local totalEnemies, activeWaves = totalEnemyCount()
    local summaryCard = addCard(self.Content, "SummaryCard", "Current Encounter",
        string.format("%d active wave(s), %d total enemy(s) across Waves 1-3.", activeWaves, totalEnemies))

    for w = 1, MAX_WAVES do
        addRule(summaryCard)
        local wave = state.waves[w]
        local count = waveEnemyCount(wave)
        local waveHead, waveHeadRect = object("WaveHead" .. w, summaryCard)
        group(waveHead, false, 16, 28, 12).childAlignment = U.TextAnchor.MiddleLeft
        words(waveHeadRect,
            string.format("Wave %d  <color=#555555>(%d / %d enemies)</color>", w, count, MAX_WAVE_ENEMIES),
            28, U.Color(0.08, 0.08, 0.08, 1))

        if #wave == 0 then
            local emptyRow, emptyRect = object("EmptyWave" .. w, summaryCard)
            group(emptyRow, false, 0, 44, 6).childForceExpandWidth = true
            words(emptyRect, "Empty", 22, U.Color(0.45, 0.45, 0.45, 1))
        else
            for idx, entry in ipairs(wave) do
                local eRow, eRect = object("WaveEntry", summaryCard)
                group(eRow, false, 16, 44, 6).childAlignment = U.TextAnchor.MiddleLeft
                local desc = string.format("%dx  %s  <color=#555555>(#%d | Lv.%d | HP %s)</color>",
                    entry.count, resolveNpcName(entry.npcId), entry.npcId, entry.level, formatNumber(entry.hp))
                local txt = words(eRect, desc, 24, U.Color(0.1, 0.1, 0.1, 1))
                layoutElement(txt.gameObject, 400, nil, 1)
                local waveIndex, entryIndex = w, idx
                smallButton(eRect, "Remove", 130, U.Color(0.55, 0.14, 0.14, 1), function()
                    table.remove(state.waves[waveIndex], entryIndex)
                    self:ShowTab(1)
                end)
            end
        end
    end

    addRule(summaryCard)
    local clearRow, clearRect = object("ClearRow", summaryCard)
    group(clearRow, false, 20, 28, 14).childAlignment = U.TextAnchor.MiddleLeft
    layoutElement(object("Spacer", clearRect), 0, 0, 1)
    button(clearRect, "Clear All", function()
        state.waves = {{}, {}, {}}
        showToast("Cleared all Arena Forge waves.", false)
        self:ShowTab(1)
    end)
end
--endregion

--region Tab 2: Modifiers & Presets
local function buildModifiersTab(self)
    -- Card 1: Arena Stage & Buff Modifiers
    local modCard = addCard(self.Content, "ModifiersCard", "Arena & Buff Modifiers",
        "Select the Reform balance arena stage and SimulateTrain ATK/HP buff tiers (0-6).")
    local row1, rect1 = object("StageRow", modCard)
    group(row1, false, 24, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    local stageOpts = {}
    for _, opt in ipairs(ensureStageOptions()) do
        stageOpts[#stageOpts + 1] = {label = opt.label, value = opt.id}
    end
    addDropdown(rect1, "Arena Stage (30162552-30162562)", 540, 1, stageOpts, state.stageId, function(v)
        state.stageId = v
    end)

    local buffOpts = {}
    for b = 0, BUFF_MAX do
        buffOpts[#buffOpts + 1] = {label = b == 0 and "0 (Off)" or ("Tier " .. tostring(b)), value = b}
    end
    addDropdown(rect1, "ATK Buff (0-6)", 240, 0, buffOpts, state.atkLevel, function(v)
        state.atkLevel = v
    end)
    addDropdown(rect1, "HP Buff (0-6)", 240, 0, buffOpts, state.hpLevel, function(v)
        state.hpLevel = v
    end)

    local pad1 = object("Pad", modCard)
    layoutElement(pad1, nil, 10)

    -- Card 2: Dynamic Quick Presets
    local presets = buildPresets()
    local presetCard = addCard(self.Content, "PresetsCard", "Quick Presets",
        "Generated dynamically from your client's boss & enemy tables.")

    if #presets == 0 then
        local emptyRow, emptyRect = object("NoPresets", presetCard)
        group(emptyRow, true, 0, 28, 16).childForceExpandWidth = true
        words(emptyRect, "Catalog is empty; presets unavailable.", 24, U.Color(0.4, 0.4, 0.4, 1))
    else
        for _, preset in ipairs(presets) do
            addRule(presetCard)
            local pRow, pRect = object("PresetRow", presetCard)
            group(pRow, false, 20, 28, 14).childAlignment = U.TextAnchor.MiddleLeft
            local infoGo, infoRect = object("Info", pRect)
            group(infoGo, true, 4).childForceExpandWidth = true
            layoutElement(infoGo, 400, nil, 1)
            words(infoRect, preset.name, 30, U.Color(0.08, 0.08, 0.08, 1))
            words(infoRect, preset.desc, 22, U.Color(0.35, 0.35, 0.35, 1))
            local chosen = preset
            button(pRect, "Load Preset", function()
                state.atkLevel = chosen.atkLevel
                state.hpLevel = chosen.hpLevel
                state.waves = {{}, {}, {}}
                for w = 1, MAX_WAVES do
                    for _, e in ipairs(chosen.waves[w] or {}) do
                        table.insert(state.waves[w], {npcId = e.npcId, level = e.level, hp = e.hp, count = e.count})
                    end
                end
                local code = formatShareCode()
                if code then state.importCode = code end
                showToast("Loaded preset: " .. chosen.name, false)
                self:ShowTab(2)
            end)
        end
    end

    local pad2 = object("Pad", presetCard)
    layoutElement(pad2, nil, 10)
end
--endregion

--region Tab 3: Share & Launch
local function buildShareTab(self)
    local liveCode, codeErr = formatShareCode()
    if liveCode and state.importCode == "" then
        state.importCode = liveCode
    end

    -- Card 1: Share Code Display, Copy & Import
    local shareCard = addCard(self.Content, "ShareCard", "Share Code",
        "Copy your encounter code to share, or paste an AF1:... code to import.")

    local displayRow, displayRect = object("LiveCodeRow", shareCard)
    group(displayRow, true, 6, 28, 14).childForceExpandWidth = true
    words(displayRect, "Current Share Code:", 24, U.Color(0.25, 0.25, 0.25, 1))
    local codeBox, codeBoxRect = object("CodeBox", displayRect)
    codeBox:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
    group(codeBox, true, 0, 14, 10, 14, 10).childForceExpandWidth = true
    words(codeBoxRect, liveCode or ("<color=#8A1212>" .. tostring(codeErr) .. "</color>"), 24, U.Color(0.08, 0.08, 0.08, 1))

    addRule(shareCard)
    local editRow, editRect = object("EditCodeRow", shareCard)
    group(editRow, false, 20, 28, 14).childForceExpandWidth = true
    local importInput = addInputField(editRect, "Import / Edit Share Code", 600, 1, {
        numeric = false,
        limit = 256,
        placeholder = "AF1:30162552:a0:h0:w1=...",
        value = liveCode or state.importCode,
        onChange = function(v) state.importCode = v end,
    })

    local shareBtns, shareBtnsRect = object("ShareBtns", shareCard)
    group(shareBtns, false, 24, 28, 12).childAlignment = U.TextAnchor.MiddleLeft
    layoutElement(object("Spacer", shareBtnsRect), 0, 0, 1)

    button(shareBtnsRect, "Copy Code", function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        U.GUIUtility.systemCopyBuffer = code
        state.importCode = code
        if importInput then importInput.text = code end
        showToast("Copied Arena Forge share code.", false)
        addLog("Copied: " .. code, false)
    end)

    button(shareBtnsRect, "Import Code", function()
        local raw = importInput and importInput.text or state.importCode
        local parsed, err = parseShareCode(raw)
        if not parsed then
            showReply(err, true)
            return
        end
        state.stageId = parsed.stageId
        state.atkLevel = parsed.atkLevel
        state.hpLevel = parsed.hpLevel
        state.waves = parsed.waves
        state.importCode = formatShareCode() or raw
        showToast("Imported Arena Forge encounter.", false)
        addLog("Imported: " .. state.importCode, false)
        self:ShowTab(3)
    end)

    local pad1 = object("Pad", shareCard)
    layoutElement(pad1, nil, 10)

    -- Card 2: Arm, Launch & Personal Best
    local launchCard = addCard(self.Content, "LaunchCard", "Launch & Records",
        "Arm the encounter on the server and jump straight into PGR's Battle Role Room.")

    local launchRow, launchRect = object("LaunchRow", launchCard)
    group(launchRow, false, 24, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    button(launchRect, "Arm & Enter Battle Room", function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        local targetStageId = state.stageId
        sendCommand("arenaforge arm " .. code, function(reply, isErr)
            local failed = isErr or isErrorReply(reply)
            showReply(reply, failed)
            if not failed then
                pcall(XLuaUiManager.Close, UI_NAME)
                local ok, openErr = pcall(XLuaUiManager.Open, "UiBattleRoleRoom", targetStageId)
                if not ok then
                    local log = rawget(_G, "XLog")
                    if log then log.Error("Arena Forge: failed to open UiBattleRoleRoom: " .. tostring(openErr)) end
                    showToast("Armed! Open stage " .. tostring(targetStageId) .. " manually.", true)
                end
            end
        end)
    end)

    button(launchRect, "Disarm", function()
        sendCommand("arenaforge clear", showReply)
    end)

    button(launchRect, "Check PB", function()
        local code = formatShareCode()
        if code then
            sendCommand("arenaforge pb " .. code, showReply)
        else
            sendCommand("arenaforge pb", showReply)
        end
    end)

    local pad2 = object("Pad", launchCard)
    layoutElement(pad2, nil, 10)
end
--endregion

--region Screen Lifecycle
local TAB_BUTTONS = {"BtnVoice", "BtnGraphics", "BtnFight"}
local TAB_TITLES = {"Waves", "Modifiers & Presets", "Share & Launch"}
local UNUSED = {
    "BtnOther", "BtnDownload", "BtnPush",
    "BtnFpsGame", "BtnDlcHunt", "BtnSpecialTrain", "BtnInstruction",
    "BtnGeneralSkill", "BtnAccount", "BtnInfoTip",
}

function Ui.OnAwake(self)
    XTool.InitUiObject(self)
    state.ui = self
    for _, name in ipairs(UNUSED) do
        if self[name] and not XTool.UObjIsNil(self[name]) then
            self[name].gameObject:SetActiveEx(false)
        end
    end
    self.BtnDefault.transform.parent.gameObject:SetActiveEx(false)
    self.PanelAsset.gameObject:SetActiveEx(false)
    local stageNameObj = self.Transform:Find("SafeAreaContentPane/SubPanels/TxtStageName")
    if stageNameObj then stageNameObj.gameObject:SetActiveEx(false) end
    self.BtnBack.CallBack = function() self:Close() end
    self.BtnMainUi.CallBack = function() XLuaUiManager.RunMain() end
    self.PanelTabToggles:Init((function()
        local tabs = {}
        for i, name in ipairs(TAB_BUTTONS) do
            tabs[i] = self[name]
            self[name].gameObject:SetActiveEx(true)
            self[name]:SetNameByGroup(0, TAB_TITLES[i])
            local texts = self[name].gameObject:GetComponentsInChildren(typeof(UI.Text), true)
            for t = 0, texts.Length - 1 do
                texts[t].resizeTextForBestFit = true
                texts[t].resizeTextMinSize = 18
                texts[t].resizeTextMaxSize = texts[t].fontSize
            end
        end
        return tabs
    end)(), function(index) self:ShowTab(index) end)
end

function Ui.OnStart(self)
    loadTemplates()
    ensureCatalog()
    local panel = self.PanelOther:LoadPrefab(PREFAB_OTHER)
    local transform = panel.transform
    self.Title = transform:Find("Biaoti/TextTitle"):GetComponent(typeof(UI.Text))
    self.Title.horizontalOverflow = U.HorizontalWrapMode.Overflow
    self.Scroll = transform:Find("SView "):GetComponent(typeof(UI.ScrollRect))
    self.Content = transform:Find("SView /Viewport/PanelContent")
    clearChildren(self.Content)
    local layout = self.Content:GetComponent(typeof(UI.VerticalLayoutGroup))
    layout.spacing = 32
    layout.padding = U.RectOffset(0, 0, 10, 40)
    layout.childControlWidth, layout.childControlHeight = true, true
    layout.childForceExpandWidth, layout.childForceExpandHeight = true, false
    self.Content:GetComponent(typeof(UI.ContentSizeFitter)).verticalFit = UI.ContentSizeFitter.FitMode.PreferredSize
    self.PanelOther.gameObject:SetActiveEx(true)

    -- 3-line reply log at the bottom strip of the panel, matching AscNet Menu.
    local go = clone("label", self.PanelTabToggles.transform.parent)
    local logText = go:GetComponent(typeof(UI.Text))
    logText.fontSize = 24
    logText.horizontalOverflow, logText.verticalOverflow = U.HorizontalWrapMode.Wrap, U.VerticalWrapMode.Truncate
    logText.alignment = U.TextAnchor.UpperLeft
    logText.supportRichText = true
    logText.raycastTarget = false
    local rect = go:GetComponent(typeof(U.RectTransform))
    rect.anchorMin, rect.anchorMax = U.Vector2(0, 0), U.Vector2(0, 0)
    rect.pivot = U.Vector2(0, 0)
    rect.sizeDelta = U.Vector2(1300, 100)
    rect.anchoredPosition = U.Vector2(445, 10)
    local fitter = go:GetComponent(typeof(UI.ContentSizeFitter))
    if fitter then fitter.enabled = false end
    self.ReplyLog = logText
    renderLog(self)

    self.PanelTabToggles:SelectIndex(state.activeTab or 1)
end

function Ui.OnDestroy(self)
    if state.ui == self then state.ui = nil end
end

function Ui.ShowTab(self, index)
    state.activeTab = index
    self.Title.text = "Arena Forge  -  " .. (TAB_TITLES[index] or "")
    clearChildren(self.Content)
    if index == 1 then
        buildWavesTab(self)
    elseif index == 2 then
        buildModifiersTab(self)
    elseif index == 3 then
        buildShareTab(self)
    end
    UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    self.Content.anchoredPosition = U.Vector2.zero
    self:PlayAnimation("AnimQieHuanEnable")
end

-- One class registered once; methods delegate through state.impl so hot reload takes effect immediately.
local function register()
    if not XLuaUiManager.GetUiClass(UI_NAME) then
        local class = XLuaUiManager.Register(XLuaUi, UI_NAME)
        for name in pairs({OnAwake = 1, OnStart = 1, OnDestroy = 1, ShowTab = 1}) do
            class[name] = function(self, ...) return state.impl[name](self, ...) end
        end
    end
    if not state.registered then
        CS.XUiManager.Instance:Register(UI_NAME, CS.XUiType.Normal, CS.XUiResType.Bundle, true, PREFAB_SET, "", "", 0,
            false, false, 0, "")
        state.registered = true
    end
end
--endregion

local function available()
    local player = rawget(_G, "XPlayer")
    if not (player and player.Id) then return false end
    local ok, fighting = pcall(function() return CS.XFight.IsRunning end)
    return not (ok and fighting)
end

function Forge.Open()
    if not available() then return end
    register()
    XLuaUiManager.Open(UI_NAME)
end

function Forge.Toggle()
    if XLuaUiManager.IsUiShow(UI_NAME) then
        XLuaUiManager.Close(UI_NAME)
    else
        Forge.Open()
    end
end

return Forge
