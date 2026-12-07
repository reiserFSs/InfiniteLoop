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

local COLOR_FIGHT = U.Color(0.75, 0.14, 0.18, 1)
local COLOR_PRIMARY = U.Color(0.14, 0.34, 0.62, 1)
local COLOR_ACCENT = U.Color(0.42, 0.22, 0.62, 1)
local COLOR_DARK = U.Color(0.18, 0.18, 0.20, 1)
local COLOR_MUTED = U.Color(0.32, 0.32, 0.35, 1)
local COLOR_DANGER = U.Color(0.58, 0.14, 0.14, 1)

-- The 6 base Reform Balance stages (30162552..30162557) each load a distinct 3D arena terrain.
local ARENAS = {
    {id = 30162552, name = "Arena I",   scene = "Scene05202a"},
    {id = 30162553, name = "Arena II",  scene = "Scene05302"},
    {id = 30162554, name = "Arena III", scene = "Scene05802b"},
    {id = 30162555, name = "Arena IV",  scene = "Scene06102c"},
    {id = 30162556, name = "Arena V",   scene = "Scene06302a"},
    {id = 30162557, name = "Arena VI",  scene = "Scene06602s"},
}

local RANDOMIZER_MODES = {
    {
        id = "balanced",
        name = "Balanced",
        desc = "2 waves · mixed elites + bosses · random arena",
        color = U.Color(0.16, 0.44, 0.48, 1),
    },
    {
        id = "boss_rush",
        name = "Boss Rush",
        desc = "3 waves · 1-2 bosses per wave · random arena",
        color = U.Color(0.62, 0.18, 0.24, 1),
    },
    {
        id = "swarm",
        name = "Swarm",
        desc = "2-3 waves · 4-6 enemies per wave · random arena",
        color = U.Color(0.58, 0.32, 0.10, 1),
    },
    {
        id = "chaos",
        name = "Chaos",
        desc = "1-3 waves · random bosses, difficulty, arena & BGM",
        color = U.Color(0.42, 0.22, 0.62, 1),
    },
}

local DIFFICULTIES = {
    {
        id = 1,
        name = "Normal",
        shortDesc = "Lv.80 · 1.0x HP · No Buffs",
        level = 80,
        hpScale = 1.0,
        atkLevel = 0,
        hpLevel = 0,
        color = U.Color(0.16, 0.48, 0.26, 1),
        hex = "#1E6B38",
    },
    {
        id = 2,
        name = "Hard",
        shortDesc = "Lv.100 · 1.5x HP · Buffs +2",
        level = 100,
        hpScale = 1.5,
        atkLevel = 2,
        hpLevel = 2,
        color = U.Color(0.16, 0.36, 0.62, 1),
        hex = "#23528F",
    },
    {
        id = 3,
        name = "Nightmare",
        shortDesc = "Lv.130 · 2.5x HP · Buffs +4",
        level = 130,
        hpScale = 2.5,
        atkLevel = 4,
        hpLevel = 4,
        color = U.Color(0.68, 0.30, 0.08, 1),
        hex = "#9E4612",
    },
    {
        id = 4,
        name = "Hell",
        shortDesc = "Lv.160 · 4.0x HP · Buffs +6",
        level = 160,
        hpScale = 4.0,
        atkLevel = 6,
        hpLevel = 6,
        color = U.Color(0.65, 0.11, 0.15, 1),
        hex = "#991A22",
    },
}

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
        atkLevel = 2,
        hpLevel = 2,
        difficulty = 2,
        waves = {{}, {}, {}},
        form = {wave = 1, npcId = "", level = "100", hp = tostring(DEFAULT_HP), count = 1, search = ""},
        quickCode = "",
        importCode = "",
        bgmMode = "default",
        bgmCueId = nil,
        bgmName = "",
        bgmSearch = "",
        bgmCatalog = nil,
        lastRandomSummary = nil,
        armed = nil,
        cmdPending = nil,
        cmdWrapper = nil,
        activeTab = 1,
    }
    rawset(_G, "XAscNetArenaForgeState", state)
else
    -- Ensure new fields exist when hot-reloading over an older state table.
    if not state.difficulty then state.difficulty = 2 end
    if state.quickCode == nil then state.quickCode = "" end
    if state.importCode == nil then state.importCode = "" end
    if not state.bgmMode then state.bgmMode = "default" end
    if state.bgmName == nil then state.bgmName = "" end
    if state.bgmSearch == nil then state.bgmSearch = "" end
    if not state.waves then state.waves = {{}, {}, {}} end
    if not state.form then
        state.form = {wave = 1, npcId = "", level = "100", hp = tostring(DEFAULT_HP), count = 1, search = ""}
    end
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

local function getDifficulty(id)
    local idx = id or state.difficulty or 2
    return DIFFICULTIES[idx] or DIFFICULTIES[2]
end

local function getArena(stageId)
    local sid = tonumber(stageId or state.stageId) or STAGE_MIN
    for _, arena in ipairs(ARENAS) do
        if arena.id == sid then return arena end
    end
    return ARENAS[1]
end

local function ensureRngSeeded()
    if state.rngSeeded then return end
    state.rngSeeded = true
    local okT, t = pcall(os.time)
    local frame = 0
    pcall(function() frame = U.Time.frameCount or 0 end)
    math.randomseed((okT and tonumber(t) or 12345) + frame * 31)
    math.random(); math.random(); math.random()
end

local function ensureBgmCatalog()
    if state.bgmCatalog and #state.bgmCatalog > 0 then return state.bgmCatalog end
    local list, seenCue = {}, {}
    pcall(function()
        local rows = nil
        local xmvca = rawget(_G, "XMVCA")
        local mp = xmvca and xmvca.XMusicPlayer
        if mp and type(mp.COGetMusicPlayerAlbumCOList) == "function" then
            rows = mp:COGetMusicPlayerAlbumCOList()
        end
        if type(rows) ~= "table" then
            local xtm = rawget(_G, "XTableManager")
            local xtable = rawget(_G, "XTable")
            if xtm and xtable and xtable.XTableMusicPlayerAlbum then
                rows = xtm.ReadByIntKey("Share/MiniActivity/MusicPlayer/MusicPlayerAlbum.tab", xtable.XTableMusicPlayerAlbum, "Id")
            end
        end
        if type(rows) == "table" then
            for _, row in pairs(rows) do
                local cueId = tonumber(row.CueId)
                if cueId and cueId > 0 and not row.IsDisable and not seenCue[cueId] then
                    seenCue[cueId] = true
                    local name = trim(row.Name)
                    if name == "" then name = "Track " .. tostring(cueId) end
                    list[#list + 1] = {
                        id = tonumber(row.Id) or cueId,
                        cueId = cueId,
                        name = name,
                        composer = trim(row.Composer),
                        priority = tonumber(row.Priority) or 0,
                    }
                end
            end
        end
    end)
    table.sort(list, function(a, b)
        if a.priority ~= b.priority then return a.priority > b.priority end
        return a.id < b.id
    end)
    state.bgmCatalog = list
    return list
end

local function searchBgmCatalog(query)
    local list = ensureBgmCatalog()
    local q = trim(query):lower()
    local out = {}
    for _, track in ipairs(list) do
        if q == ""
            or track.name:lower():find(q, 1, true)
            or track.composer:lower():find(q, 1, true)
            or tostring(track.cueId):find(q, 1, true) then
            out[#out + 1] = track
            if #out >= 6 then break end
        end
    end
    return out
end

local function formatBgmLabel()
    if state.bgmMode == "random" then
        return "Random Track (rolled on launch)"
    elseif state.bgmMode == "custom" and state.bgmCueId then
        return string.format("%s (Cue %d)", state.bgmName ~= "" and state.bgmName or "Custom", state.bgmCueId)
    end
    return "Stage Default"
end

local function resolveBgmForLaunch()
    if state.bgmMode == "custom" and state.bgmCueId then
        return state.bgmCueId, state.bgmName
    elseif state.bgmMode == "random" then
        local list = ensureBgmCatalog()
        if #list > 0 then
            ensureRngSeeded()
            local picked = list[math.random(1, #list)]
            return picked.cueId, picked.name
        end
    end
    return nil, nil
end

local function previewBgm(cueId, name)
    local audio = rawget(_G, "XLuaAudioManager")
    if audio and audio.PlayAudioByType and audio.SoundType then
        local ok = pcall(audio.PlayAudioByType, audio.SoundType.Music, cueId)
        if ok then
            showToast("Previewing BGM: " .. tostring(name or cueId), false)
            return
        end
    end
    showToast("Audio preview unavailable.", true)
end

local function waveEnemyCount(wave)
    local total = 0
    for _, entry in ipairs(wave) do
        total = total + (entry.count or 1)
    end
    return total
end

local function totalEnemyCount(waves)
    local src = waves or state.waves
    local total, activeWaves = 0, 0
    for w = 1, MAX_WAVES do
        local c = waveEnemyCount(src[w] or {})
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
    if not stageId or stageId <= 0 then return nil end
    local mvca = rawget(_G, "XMVCA")
    local fuben = mvca and mvca.XFuben
    if fuben then
        if fuben.GetStageName then
            local ok, name = pcall(fuben.GetStageName, fuben, stageId)
            if ok and type(name) == "string" then
                local clean = trim(name)
                if clean ~= "" then return clean end
            end
        end
        if fuben.GetStageCfg then
            local ok, cfg = pcall(fuben.GetStageCfg, fuben, stageId)
            if ok and type(cfg) == "table" and type(cfg.Name) == "string" then
                local clean = trim(cfg.Name)
                if clean ~= "" then return clean end
            end
        end
    end
    local fubenCfg = rawget(_G, "XFubenConfigs")
    if fubenCfg and fubenCfg.GetStageName then
        local ok, name = pcall(fubenCfg.GetStageName, stageId)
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
    if state.catalog and #state.catalog > 0 then return state.catalog end
    local byId = {}
    local tableMgr = rawget(_G, "XTableManager")
    local xtable = rawget(_G, "XTable")
    local simLoaded = 0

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
                            simLoaded = simLoaded + 1
                        end
                    end
                end
            end
        else
            local log = rawget(_G, "XLog")
            if log then log.Warning("[ArenaForge] SimulateTrainMonster load failed: " .. tostring(rows)) end
        end
    end

    -- 1b. Fallback: if ReadByIntKey returned nothing (e.g. table already consumed or edition diff),
    -- read directly from XPracticeConfigs' already-initialized SimulateTrainMonster cache.
    if simLoaded == 0 then
        local practice = rawget(_G, "XPracticeConfigs")
        if practice and practice.GetSimulateTrainMonsterStageId and practice.GetSimulateTrainMonsterNpcId then
            for _, range in ipairs({{2001, 2120}, {3001, 3200}}) do
                for id = range[1], range[2] do
                    local okS, stageId = pcall(practice.GetSimulateTrainMonsterStageId, id)
                    local okN, rawNpcs = pcall(practice.GetSimulateTrainMonsterNpcId, id)
                    if okS and type(stageId) == "number" and stageId > 0 and okN and rawNpcs then
                        local name = getStageName(stageId) or ("Boss #" .. tostring(id))
                        local npcIds = type(rawNpcs) == "table" and rawNpcs or {rawNpcs}
                        for _, rawNpcId in ipairs(npcIds) do
                            local npcId = tonumber(rawNpcId)
                            if npcId and npcId > 0 then
                                npcId = math.floor(npcId)
                                if not byId[npcId] then
                                    byId[npcId] = {
                                        npcId = npcId,
                                        name = name,
                                        level = 100,
                                        hp = DEFAULT_HP,
                                        hasTableHp = false,
                                        label = "BOSS",
                                        isBoss = true,
                                    }
                                end
                            end
                        end
                    end
                end
            end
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

    if #list > 0 then
        state.catalog = list
        state.catalogById = byId
    end
    return list
end

local function searchCatalog(query)
    local catalog = ensureCatalog()
    local text = trim(query):lower()
    local found = {}
    if text == "" then
        local seenName = {}
        for _, entry in ipairs(catalog) do
            local nk = entry.name:lower()
            if not seenName[nk] then
                seenName[nk] = true
                found[#found + 1] = entry
                if #found >= SEARCH_LIMIT then break end
            end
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
    return entry and entry.name or ("Boss #" .. tostring(npcId))
end

local function computeBossStats(entry, diff)
    local baseHp = (entry and entry.hp and entry.hp > 0) and entry.hp or DEFAULT_HP
    local hp = math.floor(baseHp * (diff.hpScale or 1.0))
    if hp < 1 then hp = 1 elseif hp > MAX_HP then hp = MAX_HP end
    local lv = diff.level or (entry and entry.level) or 100
    if lv < 1 then lv = 1 elseif lv > MAX_LEVEL then lv = MAX_LEVEL end
    return lv, hp
end

local function applyDifficultyToEncounter(diff)
    state.difficulty = diff.id
    state.atkLevel = diff.atkLevel
    state.hpLevel = diff.hpLevel
    ensureCatalog()
    for w = 1, MAX_WAVES do
        for _, slot in ipairs(state.waves[w]) do
            local catEntry = state.catalogById and state.catalogById[slot.npcId]
            local lv, hp = computeBossStats(catEntry, diff)
            slot.level = lv
            slot.hp = hp
        end
    end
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

--region Share Code Codec & Launch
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
        return nil, "Add at least one boss to a wave first."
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

local function armAndLaunch(code, targetStageId, activeWaves, totalEnemies)
    local bgmCueId, bgmName = resolveBgmForLaunch()
    sendCommand("arenaforge arm " .. code, function(reply, isErr)
        local failed = isErr or isErrorReply(reply)
        showReply(reply, failed)
        if not failed then
            state.armed = {
                active = true,
                code = code,
                stageId = targetStageId,
                waves = activeWaves or 1,
                enemies = totalEnemies or 1,
                bgmCueId = bgmCueId,
                bgmName = bgmName,
            }
            pcall(XLuaUiManager.Close, UI_NAME)
            -- Reform Balance stages (Type 44) read XReform2ndManager.GetTeam(rootStageId) inside PreFight;
            -- pass that exact team to UiBattleRoleRoom so player squad edits are what enter battle.
            local team = nil
            pcall(function()
                local rootId = XMVCA.XReform and XMVCA.XReform:GetRootStageId(targetStageId) or targetStageId
                team = XDataCenter.Reform2ndManager and XDataCenter.Reform2ndManager.GetTeam(rootId) or nil
            end)
            local ok, openErr = pcall(XLuaUiManager.Open, "UiBattleRoleRoom", targetStageId, team)
            if not ok then
                local log = rawget(_G, "XLog")
                if log then log.Error("Arena Forge: failed to open UiBattleRoleRoom: " .. tostring(openErr)) end
                showToast("Armed! Open stage " .. tostring(targetStageId) .. " manually.", true)
            end
        end
    end)
end

local function launchCurrentEncounter()
    local code, err = formatShareCode()
    if not code then
        showReply(err, true)
        return
    end
    local totalEnemies, activeWaves = totalEnemyCount()
    state.importCode = code
    armAndLaunch(code, state.stageId, activeWaves, totalEnemies)
end

local function rollRandomEncounter(modeId)
    ensureRngSeeded()
    local catalog = ensureCatalog()
    if #catalog == 0 then
        showToast("Enemy catalog is empty.", true)
        return false
    end
    local bosses, mobs = {}, {}
    for _, entry in ipairs(catalog) do
        if entry.isBoss then bosses[#bosses + 1] = entry else mobs[#mobs + 1] = entry end
    end
    if #bosses == 0 then bosses = catalog end
    if #mobs == 0 then mobs = catalog end

    local pickedArena = ARENAS[math.random(1, #ARENAS)]
    state.stageId = pickedArena.id

    local diffIdx = state.difficulty or 2
    local waveCount = 2
    if modeId == "boss_rush" then
        waveCount = 3
        diffIdx = math.random(2, 3)
    elseif modeId == "swarm" then
        waveCount = math.random(2, 3)
        diffIdx = math.random(1, 2)
    elseif modeId == "chaos" then
        waveCount = math.random(1, 3)
        diffIdx = math.random(1, #DIFFICULTIES)
        state.bgmMode = "random"
    end
    local diff = getDifficulty(diffIdx)
    state.difficulty = diff.id
    state.atkLevel = diff.atkLevel
    state.hpLevel = diff.hpLevel
    state.waves = {{}, {}, {}}

    local function pickFrom(pool)
        return pool[math.random(1, #pool)]
    end

    local function pushEntry(w, entry, cnt)
        local lv, hp = computeBossStats(entry, diff)
        local cur = waveEnemyCount(state.waves[w])
        local addCnt = math.min(cnt or 1, MAX_WAVE_ENEMIES - cur)
        if addCnt <= 0 then return end
        for _, existing in ipairs(state.waves[w]) do
            if existing.npcId == entry.npcId and existing.level == lv and existing.hp == hp then
                existing.count = (existing.count or 1) + addCnt
                return
            end
        end
        table.insert(state.waves[w], {npcId = entry.npcId, level = lv, hp = hp, count = addCnt})
    end

    for w = 1, waveCount do
        if modeId == "boss_rush" then
            local n = (w == waveCount) and 2 or math.random(1, 2)
            for _ = 1, n do pushEntry(w, pickFrom(bosses), 1) end
        elseif modeId == "swarm" then
            local slots = math.random(4, 6)
            while slots > 0 do
                local grp = math.min(slots, math.random(1, 3))
                pushEntry(w, pickFrom(mobs), grp)
                slots = slots - grp
            end
        elseif modeId == "chaos" then
            local n = math.random(2, 4)
            for _ = 1, n do
                local pool = (math.random(1, 100) <= 65) and bosses or mobs
                pushEntry(w, pickFrom(pool), 1)
            end
        else -- balanced
            if w < waveCount then
                pushEntry(w, pickFrom(mobs), math.random(2, 3))
                pushEntry(w, pickFrom(bosses), 1)
            else
                pushEntry(w, pickFrom(bosses), math.random(1, 2))
            end
        end
    end

    local code = formatShareCode() or ""
    local totalEnemies, activeWaves = totalEnemyCount()
    state.importCode = code
    state.quickCode = code
    state.lastRandomSummary = string.format("%s · %s · %dW / %d enemies (%s)",
        pickedArena.name, diff.name, activeWaves, totalEnemies, modeId)
    return true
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
    if #bosses < 5 then
        for _, entry in ipairs(catalog) do
            if #bosses >= 5 then break end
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
    local function entryOf(e, diff, count)
        local lv, hp = computeBossStats(e, diff)
        return {npcId = e.npcId, level = lv, hp = hp, count = count or 1}
    end

    local b1, b2, b3, b4, b5 = pick(bosses, 1), pick(bosses, 2), pick(bosses, 3), pick(bosses, 4), pick(bosses, 5)
    local m1, m2, m3 = pick(mobs, 1), pick(mobs, 2), pick(mobs, 3)

    local dHard = DIFFICULTIES[2]
    local dNight = DIFFICULTIES[3]
    local dHell = DIFFICULTIES[4]

    return {
        {
            name = "Dual Boss Clash",
            difficulty = dHard,
            waveLabel = "1 Wave",
            bossesDesc = string.format("%s + %s", b1.name, b2.name),
            atkLevel = dHard.atkLevel,
            hpLevel = dHard.hpLevel,
            waves = {
                {entryOf(b1, dHard, 1), entryOf(b2, dHard, 1)},
                {},
                {},
            },
        },
        {
            name = "3-Wave Boss Gauntlet",
            difficulty = dHard,
            waveLabel = "3 Waves",
            bossesDesc = string.format("W1: %s  |  W2: %s  |  W3: %s + %s", b1.name, b2.name, b3.name, b4.name),
            atkLevel = 3,
            hpLevel = 3,
            waves = {
                {entryOf(b1, dHard, 1)},
                {entryOf(b2, dHard, 1)},
                {entryOf(b3, dHard, 1), entryOf(b4, dHard, 1)},
            },
        },
        {
            name = "Triple Threat",
            difficulty = dNight,
            waveLabel = "1 Wave",
            bossesDesc = string.format("%s + %s + %s (all at once!)", b1.name, b2.name, b3.name),
            atkLevel = dNight.atkLevel,
            hpLevel = dNight.hpLevel,
            waves = {
                {entryOf(b1, dNight, 1), entryOf(b2, dNight, 1), entryOf(b3, dNight, 1)},
                {},
                {},
            },
        },
        {
            name = "Nightmare Rush",
            difficulty = dNight,
            waveLabel = "3 Waves",
            bossesDesc = string.format("W1: %s + %s  |  W2: %s + %s  |  W3: %s + %s",
                b2.name, b3.name, b4.name, b5.name, b1.name, b2.name),
            atkLevel = 5,
            hpLevel = 5,
            waves = {
                {entryOf(b2, dNight, 1), entryOf(b3, dNight, 1)},
                {entryOf(b4, dNight, 1), entryOf(b5, dNight, 1)},
                {entryOf(b1, dNight, 1), entryOf(b2, dNight, 1)},
            },
        },
        {
            name = "Hellfire Swarm",
            difficulty = dHell,
            waveLabel = "3 Waves",
            bossesDesc = string.format("W1: 4x %s + 4x %s  |  W2: 2x %s + %s  |  W3: %s + %s",
                m1.name, m2.name, m3.name, b1.name, b2.name, b3.name),
            atkLevel = dHell.atkLevel,
            hpLevel = dHell.hpLevel,
            waves = {
                {entryOf(m1, dHell, 4), entryOf(m2, dHell, 4)},
                {entryOf(m3, dHell, 2), entryOf(b1, dHell, 1)},
                {entryOf(b2, dHell, 1), entryOf(b3, dHell, 1)},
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

local function actionButton(parent, label, width, height, color, fontSize, callback)
    local go, rect = object("ActionBtn", parent)
    go:AddComponent(typeof(UI.Image)).color = color or COLOR_DARK
    layoutElement(go, width or 150, height or 60)
    group(go, true, 0, 12, 8, 12, 8).childForceExpandWidth = true
    local txt = words(rect, label, fontSize or 26, U.Color(1, 1, 1, 1))
    txt.alignment = U.TextAnchor.MiddleCenter
    go:AddComponent(typeof(UI.Button)).onClick:AddListener(callback)
    return go, txt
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
    words(headRect, title, 34, U.Color(1, 1, 1, 1))
    local subText = nil
    if subtitle and subtitle ~= "" then
        subText = words(headRect, subtitle, 22, U.Color(0.84, 0.84, 0.84, 1))
    end
    return rect, subText
end

local function addRule(card)
    local rule = clone("rule", card)
    layoutElement(rule, nil, 2)
end

local function addFieldCell(parent, labelText, width, flexible)
    local go, rect = object("Field", parent)
    group(go, true, 4).childForceExpandWidth = true
    layoutElement(go, width, nil, flexible or 0)
    if labelText and labelText ~= "" then
        local label = words(rect, labelText, 22, U.Color(0.2, 0.2, 0.2, 1))
        label.alignment = U.TextAnchor.LowerLeft
        layoutElement(label.gameObject, nil, 32)
    end
    return rect
end

local function addInputField(parent, labelText, width, flexible, opts)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("input", rect)
    layoutElement(go, nil, opts.height or 68)
    local input = go:GetComponent(typeof(UI.InputField))
    input.contentType = opts.numeric and UI.InputField.ContentType.IntegerNumber or UI.InputField.ContentType.Standard
    input.characterLimit = opts.limit or 40
    local placeholder = input.placeholder:GetComponent(typeof(UI.Text))
    placeholder.fontSize = 24
    placeholder.alignment = U.TextAnchor.MiddleLeft
    local pr = placeholder.rectTransform
    pr.anchorMin, pr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
    pr.offsetMin, pr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
    placeholder.text = opts.placeholder or ""
    if input.textComponent then
        input.textComponent.fontSize = 24
        input.textComponent.alignment = U.TextAnchor.MiddleLeft
        local tr = input.textComponent.rectTransform
        tr.anchorMin, tr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
        tr.offsetMin, tr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
    end
    input.text = tostring(opts.value or "")
    if opts.onChange then
        input.onValueChanged:AddListener(opts.onChange)
    end
    return input
end

local function addDropdown(parent, labelText, width, flexible, items, selectedValue, onSelect)
    local rect = addFieldCell(parent, labelText, width, flexible)
    local go = clone("select", rect)
    layoutElement(go, nil, 78)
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
    face.offsetMin, face.offsetMax = U.Vector2(14, 0), U.Vector2(-44, 0)
    caption.resizeTextForBestFit = true
    caption.resizeTextMinSize = 16
    caption.resizeTextMaxSize = caption.fontSize

    -- Re-anchor both Arrow children to the right edge so the chevron never spills out of narrow dropdowns.
    local rootTf = go.transform
    for i = 0, rootTf.childCount - 1 do
        local child = rootTf:GetChild(i)
        if child.name == "Arrow" then
            local ar = child:GetComponent(typeof(U.RectTransform))
            if ar then
                ar.anchorMin, ar.anchorMax = U.Vector2(1, 0.5), U.Vector2(1, 0.5)
                ar.pivot = U.Vector2(0.5, 0.5)
                ar.anchoredPosition = U.Vector2(-22, 0)
                ar.sizeDelta = U.Vector2(24, 15)
            end
        end
    end

    -- Align the dropdown popup template & item labels to match the dropdown's actual width.
    local tplTf = rootTf:Find("Template")
    if tplTf then
        local tr = tplTf:GetComponent(typeof(U.RectTransform))
        if tr then
            tr.anchorMin, tr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 0)
            tr.pivot = U.Vector2(0.5, 1)
            tr.anchoredPosition = U.Vector2(0, -2)
            tr.sizeDelta = U.Vector2(0, 320)
        end
        local vp = tplTf:Find("Viewport")
        if vp then
            local vr = vp:GetComponent(typeof(U.RectTransform))
            if vr then
                vr.anchorMin, vr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
                vr.offsetMin, vr.offsetMax = U.Vector2(0, 0), U.Vector2(0, 0)
            end
            local item = vp:Find("Content/Item")
            if item then
                local ir = item:GetComponent(typeof(U.RectTransform))
                if ir then
                    ir.anchorMin, ir.anchorMax = U.Vector2(0, 1), U.Vector2(1, 1)
                    ir.offsetMin = U.Vector2(0, -68)
                    ir.offsetMax = U.Vector2(0, 0)
                end
                local itemLbl = item:Find("ItemLabel")
                if itemLbl then
                    local lr = itemLbl:GetComponent(typeof(U.RectTransform))
                    if lr then
                        lr.anchorMin, lr.anchorMax = U.Vector2(0, 0), U.Vector2(1, 1)
                        lr.offsetMin, lr.offsetMax = U.Vector2(14, 0), U.Vector2(-14, 0)
                    end
                end
            end
        end
    end
    return dropdown
end
--endregion

--region Tab 1: Quick Play
local function buildQuickPlayTab(self)
    -- Card 0: Randomizer Mode
    local randCard, randSubText = addCard(self.Content, "RandomizerCard", "Randomizer Mode",
        state.lastRandomSummary or "Roll a randomized encounter with random arena, waves, and enemies.")
    for idx, mode in ipairs(RANDOMIZER_MODES) do
        if idx > 1 then addRule(randCard) end
        local rRow, rRect = object("RandRow" .. idx, randCard)
        group(rRow, false, 14, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

        local infoGo, infoRect = object("RandInfo", rRect)
        group(infoGo, true, 3).childForceExpandWidth = true
        layoutElement(infoGo, 430, nil, 1)
        words(infoRect, mode.name, 26, U.Color(0.08, 0.08, 0.08, 1))
        words(infoRect, mode.desc, 21, U.Color(0.35, 0.35, 0.35, 1))

        local chosenMode = mode
        actionButton(rRect, "Roll", 125, 58, chosenMode.color, 23, function()
            if rollRandomEncounter(chosenMode.id) then
                if randSubText and not XTool.UObjIsNil(randSubText) then
                    randSubText.text = state.lastRandomSummary
                end
                showToast("Rolled " .. chosenMode.name .. " — inspect in Build Fight or click FIGHT.", false)
            end
        end)
        actionButton(rRect, "Roll & FIGHT", 185, 58, COLOR_FIGHT, 23, function()
            if rollRandomEncounter(chosenMode.id) then
                launchCurrentEncounter()
            end
        end)
    end
    local pad0 = object("Pad", randCard)
    layoutElement(pad0, nil, 8)

    -- Card 1: Featured Boss Rushes (1-click FIGHT!)
    local presets = buildPresets()
    local rushCard = addCard(self.Content, "FeaturedRushesCard", "Featured Boss Rushes",
        "Pick a fight and jump straight into Battle Role Room in one click.")

    if #presets == 0 then
        local emptyRow, emptyRect = object("NoPresets", rushCard)
        group(emptyRow, true, 0, 28, 18).childForceExpandWidth = true
        words(emptyRect, "Boss catalog is empty; try Build Fight or paste a share code below.", 24, U.Color(0.4, 0.4, 0.4, 1))
    else
        for idx, preset in ipairs(presets) do
            if idx > 1 then addRule(rushCard) end
            local pRow, pRect = object("PresetRow" .. idx, rushCard)
            group(pRow, false, 20, 28, 14).childAlignment = U.TextAnchor.MiddleLeft

            local infoGo, infoRect = object("Info", pRect)
            group(infoGo, true, 4).childForceExpandWidth = true
            layoutElement(infoGo, 500, nil, 1)

            local headerLine = string.format("%s   <color=%s>[%s · %s]</color>",
                preset.name, preset.difficulty.hex, preset.difficulty.name, preset.waveLabel)
            words(infoRect, headerLine, 28, U.Color(0.08, 0.08, 0.08, 1))
            words(infoRect, preset.bossesDesc, 22, U.Color(0.35, 0.35, 0.35, 1))

            local chosen = preset
            actionButton(pRect, "FIGHT", 180, 68, COLOR_FIGHT, 28, function()
                state.difficulty = chosen.difficulty.id
                state.atkLevel = chosen.atkLevel
                state.hpLevel = chosen.hpLevel
                state.waves = {{}, {}, {}}
                for w = 1, MAX_WAVES do
                    for _, e in ipairs(chosen.waves[w] or {}) do
                        table.insert(state.waves[w], {npcId = e.npcId, level = e.level, hp = e.hp, count = e.count})
                    end
                end
                launchCurrentEncounter()
            end)
        end
    end

    local pad1 = object("Pad", rushCard)
    layoutElement(pad1, nil, 10)

    -- Card 2: Play a Friend's Code
    local friendCard = addCard(self.Content, "FriendCodeCard", "Play a Friend's Code",
        "Paste an AF1:... share code from Discord or a friend and launch in one click.")

    local codeRow, codeRect = object("FriendCodeRow", friendCard)
    group(codeRow, false, 16, 28, 18).childAlignment = U.TextAnchor.MiddleLeft

    local codeInput = addInputField(codeRect, nil, 500, 1, {
        numeric = false,
        limit = 256,
        height = 68,
        placeholder = "AF1:30162552:a2:h2:w1=...",
        value = state.quickCode,
        onChange = function(v) state.quickCode = v end,
    })

    actionButton(codeRect, "Paste", 150, 68, COLOR_DARK, 26, function()
        local clip = trim(U.GUIUtility.systemCopyBuffer)
        if clip == "" then
            showToast("Clipboard is empty.", true)
            return
        end
        state.quickCode = clip
        if codeInput then codeInput.text = clip end
        showToast("Pasted share code.", false)
    end)

    actionButton(codeRect, "FIGHT", 180, 68, COLOR_FIGHT, 28, function()
        local raw = codeInput and codeInput.text or state.quickCode
        local parsed, err = parseShareCode(raw)
        if not parsed then
            showReply(err, true)
            return
        end
        state.stageId = parsed.stageId
        state.atkLevel = parsed.atkLevel
        state.hpLevel = parsed.hpLevel
        state.waves = parsed.waves
        local canonical = formatShareCode() or trim(raw)
        state.quickCode = canonical
        state.importCode = canonical
        local totalEnemies, activeWaves = totalEnemyCount()
        armAndLaunch(canonical, state.stageId, activeWaves, totalEnemies)
    end)

    local pad2 = object("Pad", friendCard)
    layoutElement(pad2, nil, 10)
end
--endregion

--region Tab 2: Build Fight
local function formatWaveSummary(wave)
    if #wave == 0 then return nil end
    local parts = {}
    for _, entry in ipairs(wave) do
        parts[#parts + 1] = string.format("%s x%d", resolveNpcName(entry.npcId), entry.count or 1)
    end
    return table.concat(parts, ", ")
end

local function buildComposerTab(self)
    local activeDiff = getDifficulty()

    -- Card 1: Difficulty Preset Selector
    local diffCard, diffSubText = addCard(self.Content, "DifficultyCard", "Difficulty",
        string.format("%s — %s", activeDiff.name, activeDiff.shortDesc))

    local diffRow, diffRect = object("DiffRow", diffCard)
    group(diffRow, false, 16, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    local diffButtons = {}
    local renderEncounter -- forward declared so difficulty change refreshes encounter subtitle too

    local function refreshDifficultyVisuals()
        local current = getDifficulty()
        if diffSubText and not XTool.UObjIsNil(diffSubText) then
            diffSubText.text = string.format("%s — %s", current.name, current.shortDesc)
        end
        for _, item in ipairs(diffButtons) do
            local isSelected = (item.diff.id == current.id)
            local img = item.go:GetComponent(typeof(UI.Image))
            if img then
                img.color = isSelected and item.diff.color or COLOR_MUTED
            end
            if item.txt then
                item.txt.text = isSelected and ("● " .. item.diff.name) or item.diff.name
            end
        end
    end

    for _, diff in ipairs(DIFFICULTIES) do
        local chosen = diff
        local isSelected = (chosen.id == activeDiff.id)
        local btnGo, btnTxt = actionButton(
            diffRect,
            isSelected and ("● " .. chosen.name) or chosen.name,
            200, 50,
            isSelected and chosen.color or COLOR_MUTED,
            25,
            function()
                applyDifficultyToEncounter(chosen)
                refreshDifficultyVisuals()
                if renderEncounter then renderEncounter() end
                showToast(string.format("Difficulty: %s (%s)", chosen.name, chosen.shortDesc), false)
            end
        )
        layoutElement(btnGo, 180, 50, 1)
        diffButtons[#diffButtons + 1] = {diff = chosen, go = btnGo, txt = btnTxt}
    end

    -- Card 1b: Arena & Music Selection
    local currentArena = getArena()
    local envCard, envSubText = addCard(self.Content, "ArenaMusicCard", "Arena & Music",
        string.format("Arena: %s (%s)  ·  BGM: %s", currentArena.name, currentArena.scene, formatBgmLabel()))

    local arenaRow, arenaRect = object("ArenaRow", envCard)
    group(arenaRow, false, 10, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

    local arenaButtons = {}
    local function refreshEnvVisuals()
        local a = getArena()
        if envSubText and not XTool.UObjIsNil(envSubText) then
            envSubText.text = string.format("Arena: %s (%s)  ·  BGM: %s", a.name, a.scene, formatBgmLabel())
        end
        for _, item in ipairs(arenaButtons) do
            local sel = (item.arena.id == a.id)
            local img = item.go:GetComponent(typeof(UI.Image))
            if img then img.color = sel and COLOR_PRIMARY or COLOR_MUTED end
            if item.txt then item.txt.text = sel and ("● " .. item.arena.name) or item.arena.name end
        end
    end

    for _, arena in ipairs(ARENAS) do
        local chosen = arena
        local sel = (chosen.id == currentArena.id)
        local aGo, aTxt = actionButton(arenaRect, sel and ("● " .. chosen.name) or chosen.name, 130, 48,
            sel and COLOR_PRIMARY or COLOR_MUTED, 21, function()
                state.stageId = chosen.id
                refreshEnvVisuals()
                showToast(string.format("Arena: %s (%s)", chosen.name, chosen.scene), false)
            end)
        layoutElement(aGo, 120, 48, 1)
        arenaButtons[#arenaButtons + 1] = {arena = chosen, go = aGo, txt = aTxt}
    end

    addRule(envCard)

    local bgmModeRow, bgmModeRect = object("BgmModeRow", envCard)
    group(bgmModeRow, false, 12, 28, 10).childAlignment = U.TextAnchor.MiddleLeft

    local bgmDefaultGo, bgmRandomGo
    local function refreshBgmButtons()
        if bgmDefaultGo then
            local img = bgmDefaultGo:GetComponent(typeof(UI.Image))
            if img then img.color = (state.bgmMode == "default") and COLOR_PRIMARY or COLOR_MUTED end
        end
        if bgmRandomGo then
            local img = bgmRandomGo:GetComponent(typeof(UI.Image))
            if img then img.color = (state.bgmMode == "random") and COLOR_ACCENT or COLOR_MUTED end
        end
        refreshEnvVisuals()
    end

    bgmDefaultGo = actionButton(bgmModeRect, "Stage Default", 185, 56,
        state.bgmMode == "default" and COLOR_PRIMARY or COLOR_MUTED, 21, function()
            state.bgmMode = "default"
            state.bgmCueId = nil
            state.bgmName = ""
            refreshBgmButtons()
            showToast("BGM: Stage Default", false)
        end)
    bgmRandomGo = actionButton(bgmModeRect, "Random BGM", 185, 56,
        state.bgmMode == "random" and COLOR_ACCENT or COLOR_MUTED, 21, function()
            state.bgmMode = "random"
            refreshBgmButtons()
            showToast("BGM: Random Track on launch", false)
        end)

    local bgmMatchesGo, bgmMatchesRect
    local function renderBgmMatches(query)
        if not bgmMatchesRect then return end
        clearChildren(bgmMatchesRect)
        if trim(query) == "" and state.bgmMode ~= "custom" then
            UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
            return
        end
        local tracks = searchBgmCatalog(query)
        if #tracks == 0 then
            local emptyGo, emptyRect = object("NoBgm", bgmMatchesRect)
            emptyGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
            group(emptyGo, true, 0, 14, 8, 14, 8).childForceExpandWidth = true
            words(emptyRect, "No matching BGM tracks found.", 22, U.Color(0.35, 0.35, 0.35, 1))
        else
            for _, track in ipairs(tracks) do
                local chosen = track
                local isPicked = (state.bgmMode == "custom" and state.bgmCueId == chosen.cueId)
                local tGo, tRect = object("BgmRow", bgmMatchesRect)
                tGo:AddComponent(typeof(UI.Image)).color = isPicked and U.Color(0.86, 0.91, 0.98, 1) or U.Color(0.93, 0.93, 0.94, 1)
                group(tGo, false, 10, 14, 6, 12, 6).childAlignment = U.TextAnchor.MiddleLeft
                local label = chosen.composer ~= ""
                    and string.format("%s  <color=#555555>— %s</color>", chosen.name, chosen.composer)
                    or chosen.name
                local lblText = words(tRect, label, 22, U.Color(0.08, 0.08, 0.08, 1))
                layoutElement(lblText.gameObject, 320, nil, 1)
                actionButton(tRect, "Preview", 115, 42, COLOR_DARK, 20, function()
                    previewBgm(chosen.cueId, chosen.name)
                end)
                actionButton(tRect, isPicked and "Selected" or "Select", 120, 42,
                    isPicked and COLOR_ACCENT or COLOR_PRIMARY, 20, function()
                        state.bgmMode = "custom"
                        state.bgmCueId = chosen.cueId
                        state.bgmName = chosen.name
                        refreshBgmButtons()
                        renderBgmMatches(state.bgmSearch)
                        showToast("BGM selected: " .. chosen.name, false)
                    end)
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    addInputField(bgmModeRect, nil, 300, 1, {
        numeric = false,
        limit = 50,
        height = 56,
        placeholder = "Search BGM track (e.g. Narwhal, Lamia, Hikari)...",
        value = state.bgmSearch,
        onChange = function(v)
            state.bgmSearch = v
            renderBgmMatches(v)
        end,
    })

    bgmMatchesGo, bgmMatchesRect = object("BgmMatches", envCard)
    group(bgmMatchesGo, true, 5, 28, 0, 28, 10).childForceExpandWidth = true
    renderBgmMatches(state.bgmSearch)

    state.activeWave = state.activeWave or 1
    local renderMatches

    -- Card 2: Your Encounter
    local encounterCard, encounterSubText = addCard(self.Content, "EncounterCard", "Your Encounter",
        "Click a wave to select it, then pick bosses below.")

    local encounterBody, encounterBodyRect = object("EncounterBody", encounterCard)
    group(encounterBody, true, 5, 28, 8, 28, 6).childForceExpandWidth = true

    renderEncounter = function()
        clearChildren(encounterBodyRect)
        local totalEnemies, activeWaves = totalEnemyCount()
        local currentDiff = getDifficulty()
        if encounterSubText and not XTool.UObjIsNil(encounterSubText) then
            if totalEnemies == 0 then
                encounterSubText.text = string.format("Wave %d selected — click a wave or pick bosses below.", state.activeWave)
            else
                encounterSubText.text = string.format("%d wave(s), %d boss(es) ready (%s) — Wave %d selected.",
                    activeWaves, totalEnemies, currentDiff.name, state.activeWave)
            end
        end

        for w = 1, MAX_WAVES do
            local wave = state.waves[w]
            local waveCount = waveEnemyCount(wave)
            local summary = formatWaveSummary(wave)
            local isActiveWave = (state.activeWave == w)

            local wBox, wRect = object("WaveBox" .. w, encounterBodyRect)
            local wBg = wBox:AddComponent(typeof(UI.Image))
            wBg.color = isActiveWave and U.Color(0.86, 0.91, 0.98, 1) or U.Color(0.94, 0.94, 0.95, 1)
            local wBtn = wBox:AddComponent(typeof(UI.Button))
            wBtn.targetGraphic = wBg
            local waveTarget = w
            wBtn.onClick:AddListener(function()
                state.activeWave = waveTarget
                renderEncounter()
                if renderMatches then renderMatches(state.form.search or "") end
                if self.Scroll and not XTool.UObjIsNil(self.Scroll) then
                    self.Scroll.verticalNormalizedPosition = 0
                end
            end)
            group(wBox, true, 4, 16, 8, 16, 8).childForceExpandWidth = true

            local prefix = isActiveWave and "▶ " or ""
            if not summary then
                words(wRect,
                    string.format("%sWave %d:  <color=#666666>Empty — click to add bosses</color>", prefix, w),
                    23, isActiveWave and U.Color(0.08, 0.25, 0.52, 1) or U.Color(0.25, 0.25, 0.25, 1))
            else
                words(wRect,
                    string.format("%sWave %d <color=#555555>(%d/%d)</color>:  %s", prefix, w, waveCount, MAX_WAVE_ENEMIES, summary),
                    23, isActiveWave and U.Color(0.06, 0.20, 0.45, 1) or U.Color(0.08, 0.08, 0.08, 1))

                for idx, entry in ipairs(wave) do
                    local eRow, eRect = object("EntryRow", wRect)
                    group(eRow, false, 12, 12, 2).childAlignment = U.TextAnchor.MiddleLeft
                    local label = words(eRect,
                        string.format("• %s  x%d", resolveNpcName(entry.npcId), entry.count or 1),
                        21, U.Color(0.18, 0.18, 0.18, 1))
                    layoutElement(label.gameObject, 300, nil, 1)

                    local waveIndex, entryIndex = w, idx
                    actionButton(eRect, "×", 52, 38, COLOR_DANGER, 24, function()
                        table.remove(state.waves[waveIndex], entryIndex)
                        renderEncounter()
                    end)
                end
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    renderEncounter()

    addRule(encounterCard)
    local actionRow, actionRect = object("EncounterActions", encounterCard)
    group(actionRow, false, 16, 28, 10).childAlignment = U.TextAnchor.MiddleLeft

    actionButton(actionRect, "Clear", 130, 54, COLOR_MUTED, 24, function()
        state.waves = {{}, {}, {}}
        renderEncounter()
        showToast("Cleared encounter.", false)
    end)

    actionButton(actionRect, "Copy Code", 180, 54, COLOR_PRIMARY, 24, function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        U.GUIUtility.systemCopyBuffer = code
        state.importCode = code
        state.quickCode = code
        showToast("Copied share code! Send it to friends.", false)
        addLog("Copied: " .. code, false)
    end)

    if state.desyncAi == nil then state.desyncAi = true end
    local desyncBtnGo, desyncBtnTxt
    desyncBtnGo, desyncBtnTxt = actionButton(
        actionRect,
        state.desyncAi and "AI Desync: ON" or "AI Desync: OFF",
        200, 54,
        state.desyncAi and COLOR_PRIMARY or COLOR_MUTED,
        22,
        function()
            state.desyncAi = not state.desyncAi
            desyncBtnTxt.text = state.desyncAi and "AI Desync: ON" or "AI Desync: OFF"
            local img = desyncBtnGo:GetComponent(typeof(UI.Image))
            if img then img.color = state.desyncAi and COLOR_PRIMARY or COLOR_MUTED end
            showToast(state.desyncAi and "AI Desync ON: duplicate bosses move independently." or "AI Desync OFF: synced spawns.", false)
        end
    )

    layoutElement(object("Spacer", actionRect), 0, 0, 1)

    actionButton(actionRect, "FIGHT", 210, 54, COLOR_FIGHT, 26, function()
        launchCurrentEncounter()
    end)

    -- Card 3: Add Bosses (click row for active wave, or + W1 / + W2 / + W3)
    local catalogCount = #ensureCatalog()
    local bossCard = addCard(self.Content, "AddBossesCard", "Add Bosses",
        catalogCount > 0
            and string.format("%d bosses & elites loaded — click any boss to add to the selected wave.", catalogCount)
            or "No bosses loaded from client tables yet — reopen after login or enter NpcId in Advanced.")

    local searchRow, searchRect = object("BossSearchRow", bossCard)
    group(searchRow, false, 16, 28, 10).childForceExpandWidth = true

    local matchesGo, matchesRect = object("BossMatches", bossCard)
    group(matchesGo, true, 6, 28, 0, 28, 14).childForceExpandWidth = true

    local function addBossToWave(entry, waveIdx)
        local currentCount = waveEnemyCount(state.waves[waveIdx])
        if currentCount + 1 > MAX_WAVE_ENEMIES then
            showToast(string.format("Wave %d is full (%d/%d).", waveIdx, currentCount, MAX_WAVE_ENEMIES), true)
            return
        end
        local diff = getDifficulty()
        local lv, hp = computeBossStats(entry, diff)
        local merged = false
        for _, existing in ipairs(state.waves[waveIdx]) do
            if existing.npcId == entry.npcId and existing.level == lv and existing.hp == hp then
                existing.count = (existing.count or 1) + 1
                merged = true
                break
            end
        end
        if not merged then
            table.insert(state.waves[waveIdx], {npcId = entry.npcId, level = lv, hp = hp, count = 1})
        end
        state.activeWave = waveIdx
        renderEncounter()
        showToast(string.format("Added %s to Wave %d.", entry.name, waveIdx), false)
    end

    renderMatches = function(query)
        clearChildren(matchesRect)
        local found = searchCatalog(query)
        if #found == 0 then
            local emptyGo, emptyRect = object("NoMatch", matchesRect)
            emptyGo:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.93, 1)
            group(emptyGo, true, 0, 16, 10, 16, 10).childForceExpandWidth = true
            words(emptyRect, "No matching bosses found.", 24, U.Color(0.35, 0.35, 0.35, 1))
        else
            for _, entry in ipairs(found) do
                local chosen = entry
                local rowGo, rowRect = object("BossRow", matchesRect)
                local rowBg = rowGo:AddComponent(typeof(UI.Image))
                rowBg.color = U.Color(0.93, 0.93, 0.94, 1)
                local rowBtn = rowGo:AddComponent(typeof(UI.Button))
                rowBtn.targetGraphic = rowBg
                rowBtn.onClick:AddListener(function()
                    addBossToWave(chosen, state.activeWave or 1)
                end)
                group(rowGo, false, 10, 16, 6, 12, 6).childAlignment = U.TextAnchor.MiddleLeft

                local tag = entry.isBoss and "  <color=#8A1212>[BOSS]</color>"
                    or (entry.label ~= "" and ("  <color=#555555>[" .. entry.label .. "]</color>") or "")
                local nameText = words(rowRect, entry.name .. tag, 24, U.Color(0.08, 0.08, 0.08, 1))
                layoutElement(nameText.gameObject, 320, nil, 1)

                local aw = state.activeWave or 1
                actionButton(rowRect, "+ W1", 96, 46, aw == 1 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 1) end)
                actionButton(rowRect, "+ W2", 96, 46, aw == 2 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 2) end)
                actionButton(rowRect, "+ W3", 96, 46, aw == 3 and COLOR_PRIMARY or COLOR_DARK, 22, function() addBossToWave(chosen, 3) end)
            end
        end
        UI.LayoutRebuilder.ForceRebuildLayoutImmediate(self.Content)
    end

    addInputField(searchRect, nil, 600, 1, {
        numeric = false,
        limit = 60,
        height = 66,
        placeholder = "Search boss name (e.g. Lamia, Roseblade, Huaxu)...",
        value = state.form.search,
        onChange = function(value)
            state.form.search = value
            renderMatches(value)
        end,
    })
    renderMatches(state.form.search)
end
--endregion

--region Tab 3: Advanced
local function buildAdvancedTab(self)
    local inputs = {}

    -- Card 1: Arena & Combat Buff Modifiers
    local modCard = addCard(self.Content, "AdvModifiersCard", "Arena & Combat Buff Modifiers",
        "Choose a Reform Balance arena (30162552-30162557) and fine-tune SimulateTrain ATK/HP buff tiers (0-6).")
    local row1, rect1 = object("StageRow", modCard)
    group(row1, false, 20, 28, 16).childAlignment = U.TextAnchor.MiddleLeft

    local arenaOpts = {}
    for _, arena in ipairs(ARENAS) do
        arenaOpts[#arenaOpts + 1] = {label = string.format("%s (%s)", arena.name, arena.scene), value = arena.id}
    end
    addDropdown(rect1, "Arena", 280, 1, arenaOpts, getArena().id, function(v)
        state.stageId = v
    end)

    local buffOpts = {}
    for b = 0, BUFF_MAX do
        buffOpts[#buffOpts + 1] = {label = b == 0 and "0 (Off)" or ("Tier " .. tostring(b)), value = b}
    end
    addDropdown(rect1, "ATK Buff (0-6)", 220, 0, buffOpts, state.atkLevel, function(v)
        state.atkLevel = v
    end)
    addDropdown(rect1, "HP Buff (0-6)", 220, 0, buffOpts, state.hpLevel, function(v)
        state.hpLevel = v
    end)

    local pad1 = object("Pad", modCard)
    layoutElement(pad1, nil, 8)

    -- Card 2: Manual Enemy Override
    local manualCard = addCard(self.Content, "AdvManualCard", "Manual Enemy Override",
        "Add any NpcId with custom Level (1-2000), HP (1-500M), and Count (1-8).")
    local fieldsRow, fieldsRect = object("FieldsRow", manualCard)
    group(fieldsRow, false, 16, 28, 14).childAlignment = U.TextAnchor.MiddleLeft

    addDropdown(fieldsRect, "Wave", 145, 0, {
        {label = "Wave 1", value = 1},
        {label = "Wave 2", value = 2},
        {label = "Wave 3", value = 3},
    }, state.form.wave, function(v) state.form.wave = v end)

    inputs.npcId = addInputField(fieldsRect, "NpcId", 200, 0, {
        numeric = true, limit = 10, placeholder = "NpcId", value = state.form.npcId,
        onChange = function(v) state.form.npcId = v end,
    })
    inputs.level = addInputField(fieldsRect, "Level (1-2000)", 190, 0, {
        numeric = true, limit = 5, placeholder = "100", value = state.form.level,
        onChange = function(v) state.form.level = v end,
    })
    inputs.hp = addInputField(fieldsRect, "HP (1-500M)", 240, 0, {
        numeric = true, limit = 10, placeholder = tostring(DEFAULT_HP), value = state.form.hp,
        onChange = function(v) state.form.hp = v end,
    })

    local countOpts = {}
    for c = 1, MAX_WAVE_ENEMIES do countOpts[#countOpts + 1] = {label = tostring(c), value = c} end
    addDropdown(fieldsRect, "Count", 140, 0, countOpts, state.form.count, function(v) state.form.count = v end)

    local addBtnRow, addBtnRect = object("AddBtnRow", manualCard)
    group(addBtnRow, false, 16, 28, 12).childAlignment = U.TextAnchor.MiddleLeft
    layoutElement(object("Spacer", addBtnRect), 0, 0, 1)
    actionButton(addBtnRect, "Add to Wave", 220, 62, COLOR_PRIMARY, 25, function()
        local npcId = parseInt(state.form.npcId)
        local lv = parseInt(state.form.level)
        local hp = parseInt(state.form.hp)
        local w = state.form.wave or 1
        local cnt = state.form.count or 1
        if not npcId or npcId < 1 then
            showReply("Enter a valid NpcId (> 0).", true)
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
        self:ShowTab(3)
    end)

    -- Card 3: Raw Share Code & Server Controls
    local liveCode, codeErr = formatShareCode()
    if liveCode and state.importCode == "" then
        state.importCode = liveCode
    end

    local shareCard = addCard(self.Content, "AdvShareCard", "Share Code & Server Controls",
        "Inspect, copy, or import raw AF1:... share codes, check Personal Bests, or disarm.")

    local editRow, editRect = object("EditCodeRow", shareCard)
    group(editRow, false, 16, 28, 14).childAlignment = U.TextAnchor.MiddleLeft
    local importInput = addInputField(editRect, "Raw Share Code", 560, 1, {
        numeric = false,
        limit = 256,
        placeholder = liveCode or "AF1:30162552:a0:h0:w1=...",
        value = liveCode or state.importCode,
        onChange = function(v) state.importCode = v end,
    })

    local ctrlRow, ctrlRect = object("CtrlRow", shareCard)
    group(ctrlRow, false, 16, 28, 12).childAlignment = U.TextAnchor.MiddleLeft

    actionButton(ctrlRect, "Copy", 140, 62, COLOR_DARK, 24, function()
        local code, err = formatShareCode()
        if not code then
            showReply(err, true)
            return
        end
        U.GUIUtility.systemCopyBuffer = code
        state.importCode = code
        state.quickCode = code
        if importInput then importInput.text = code end
        showToast("Copied Arena Forge share code.", false)
        addLog("Copied: " .. code, false)
    end)

    actionButton(ctrlRect, "Import", 150, 62, COLOR_PRIMARY, 24, function()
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
        local canonical = formatShareCode() or raw
        state.importCode = canonical
        state.quickCode = canonical
        showToast("Imported Arena Forge encounter.", false)
        addLog("Imported: " .. canonical, false)
        self:ShowTab(3)
    end)

    actionButton(ctrlRect, "Check PB", 165, 62, COLOR_DARK, 24, function()
        local code = formatShareCode()
        if code then
            sendCommand("arenaforge pb " .. code, showReply)
        else
            sendCommand("arenaforge pb", showReply)
        end
    end)

    actionButton(ctrlRect, "Disarm", 150, 62, COLOR_DANGER, 24, function()
        sendCommand("arenaforge clear", function(reply, isErr)
            local failed = isErr or isErrorReply(reply)
            if not failed then
                state.armed = nil
            end
            showReply(reply, failed)
        end)
    end)

    layoutElement(object("Spacer", ctrlRect), 0, 0, 1)

    actionButton(ctrlRect, "FIGHT", 175, 62, COLOR_FIGHT, 26, function()
        launchCurrentEncounter()
    end)

    local pad2 = object("Pad", shareCard)
    layoutElement(pad2, nil, 8)

    -- Card 4: 3-line Server Reply Log
    local logCard = addCard(self.Content, "AdvLogCard", "Server Reply Log",
        "Most recent 3 server replies for /arenaforge commands.")
    local logRow, logRect = object("LogRow", logCard)
    group(logRow, true, 0, 28, 14, 28, 18).childForceExpandWidth = true
    local logBox, logBoxRect = object("LogBox", logRect)
    logBox:AddComponent(typeof(UI.Image)).color = U.Color(0.93, 0.93, 0.94, 1)
    group(logBox, true, 0, 16, 12, 16, 12).childForceExpandWidth = true
    layoutElement(logBox, nil, 108)

    local logText = words(logBoxRect, "No server replies yet.", 22, U.Color(0.1, 0.1, 0.1, 1))
    logText.alignment = U.TextAnchor.UpperLeft
    logText.verticalOverflow = U.VerticalWrapMode.Truncate
    self.ReplyLog = logText
    renderLog(self)
end
--endregion

--region Screen Lifecycle
local TAB_BUTTONS = {"BtnVoice", "BtnGraphics", "BtnFight"}
local TAB_TITLES = {"Quick Play", "Build Fight", "Advanced"}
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
    layout.spacing = 28
    layout.padding = U.RectOffset(0, 0, 10, 40)
    layout.childControlWidth, layout.childControlHeight = true, true
    layout.childForceExpandWidth, layout.childForceExpandHeight = true, false
    self.Content:GetComponent(typeof(UI.ContentSizeFitter)).verticalFit = UI.ContentSizeFitter.FitMode.PreferredSize
    self.PanelOther.gameObject:SetActiveEx(true)

    self.PanelTabToggles:SelectIndex(state.activeTab or 1)
end

function Ui.OnDestroy(self)
    if state.ui == self then state.ui = nil end
end

function Ui.ShowTab(self, index)
    state.activeTab = index
    self.Title.text = "Arena Forge  -  " .. (TAB_TITLES[index] or "")
    self.ReplyLog = nil
    clearChildren(self.Content)
    if index == 1 then
        buildQuickPlayTab(self)
    elseif index == 2 then
        buildComposerTab(self)
    elseif index == 3 then
        buildAdvancedTab(self)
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
