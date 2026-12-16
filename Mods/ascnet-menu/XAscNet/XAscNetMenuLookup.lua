-- Name search behind the AscNet Menu's id fields: each kind lists {id, name, hint, key} from the client's own localized
-- config getters (names follow the game language in every edition). A list is built on first use after Lookup.Reset()
-- (the menu calls it on open), so typing only scans an already-built list. Spec: a field's "lookup" (or "lookupBy").
local Lookup = {}
local LIMIT = 8
local cache = {}

local function G(name) return rawget(_G, name) end

local function add(list, id, name, hint, extra)
    if id and name and name ~= "" then
        list[#list + 1] = {id = id, name = name, hint = hint, key = (name .. " " .. (extra or "")):lower()}
    end
end

local function plain(source, nameOf, labelKey)
    return function(tr)
        local list = {}
        for id, row in pairs(source()) do add(list, id, nameOf(id, row), tr(labelKey)) end
        return list
    end
end

local function characterName(id)
    local agency = XMVCA.XCharacter
    local ok, name = pcall(agency.GetCharacterFullNameStr, agency, id)
    return ok and name or agency:GetCharacterName(id)
end

local function equipConfigs() return XMVCA.XEquip:GetConfigEquip() end
local function equipKind(tr, config) return tr(config.Site == 0 and "l.weapon" or "l.memory") end

local kinds = {}
kinds["item"] = plain(function() return XItemConfigs.GetItemTemplates() end, function(_, row) return row.Name end, "l.item")
kinds["equip"] = function(tr)
    local list = {}
    for id, config in pairs(equipConfigs()) do
        local suit = config.SuitId > 0 and XMVCA.XEquip:GetSuitName(config.SuitId) or ""
        add(list, id, config.Name, equipKind(tr, config) .. (suit ~= "" and (" " .. suit) or ""), suit)
    end
    return list
end
kinds["equip-suit"] = plain(function() return XMVCA.XEquip:GetConfigEquipSuit() end, function(_, row) return row.Name end, "l.suit")
-- The player's own copies: the id is the record id; the wearer's name is searchable too.
kinds["owned-equip"] = function(tr)
    local list, configs = {}, equipConfigs()
    for id, equip in pairs(XMVCA.XEquip:GetEquipDic()) do
        local config = configs[equip.TemplateId]
        if config then
            local wearer = equip.CharacterId > 0 and characterName(equip.CharacterId) or nil
            add(list, id, config.Name .. " " .. tr("u.lv", equip.Level),
                equipKind(tr, config) .. ", " .. (wearer and tr("u.wornby", wearer) or tr("u.unworn")), wearer)
        end
    end
    return list
end
kinds["character"] = function(tr)
    local list = {}
    for id in pairs(XMVCA.XCharacter:GetCharacterTemplates()) do add(list, id, characterName(id), tr("l.character")) end
    return list
end
kinds["owned-character"] = function(tr)
    local list = {}
    for _, character in ipairs(XMVCA.XCharacter:GetOwnCharacterList()) do
        add(list, character.Id, characterName(character.Id), tr("l.character") .. ", " .. tr("u.lv", character.Level))
    end
    return list
end
kinds["cub"] = plain(function() return XPartnerConfigs.GetPartnerTemplateCfg() end, function(_, row) return row.Name end, "l.cub")
kinds["owned-cub"] = function(tr)
    local list = {}
    for _, cub in pairs(XDataCenter.PartnerManager.GetPartnerOverviewDataList(nil, nil, false)) do
        local carrier = cub.CharacterId > 0 and characterName(cub.CharacterId) or nil
        add(list, cub.Id, cub:GetName(),
            tr("u.lv", cub.Level) .. ", " .. (carrier and tr("u.carriedby", carrier) or tr("u.uncarried")), carrier)
    end
    return list
end
kinds["stage"] = plain(function() return XMVCA.XFuben:GetStageCfgs() end, function(_, row) return row.Name end, "l.stage")
kinds["medal"] = plain(function() return XMedalConfigs.GetMeadalConfigs() end, function(_, row) return row.Name end, "l.medal")
-- Nameplate names are content-map codes; XMedalConfigs resolves them to text.
kinds["nameplate"] = plain(function() return XTableManager.ReadByIntKey("Share/Nameplate/Nameplate.tab", XTable.XTableNameplate, "Id") end,
    function(id) return XMedalConfigs.GetNameplateName(id) end, "l.nameplate")
kinds["emoji"] = plain(function() return XTableManager.ReadByIntKey("Share/Chat/Emoji.tab", XTable.XTableEmoji, "Id") end,
    function(_, row) return row.Name end, "l.emoji")
kinds["title"] = plain(function() return XMedalConfigs.GetScoreTitlesConfigs() end, function(_, row) return row.Name end, "l.title")
kinds["chatboard"] = plain(function() return XChatConfigs.GetChatBoardCfg() end, function(_, row) return row.Name end, "l.chatboard")
kinds["portrait"] = plain(function() return XHeadPortraitConfigs.GetHeadPortraitsCfg() end, function(_, row) return row.Name end, "l.portrait")
kinds["furniture"] = plain(function() return XFurnitureConfigs.GetAllFurnitures() end, function(_, row) return row.Name end, "l.furniture")

local function num(v) return v and tonumber(tostring(v):match("^%s*(%d+)%s*$")) or nil end

local function skillName(id)
    local ok, cfg = pcall(XMVCA.XCharacter.GetSkillGradeDesWithDetailConfig, XMVCA.XCharacter, id, 1)
    if ok and cfg and cfg.Name and cfg.Name ~= "" then return cfg.Name end
    return nil
end

local function collectCharacterSkills(list, seen, character, tr, includeCharName)
    if not character or not character.SkillList then return end
    local cname = includeCharName and characterName(character.Id) or nil
    for _, skill in pairs(character.SkillList) do
        local sid = skill and skill.Id
        if sid and not seen[sid] then
            local name = skillName(sid)
            if name then
                seen[sid] = true
                local hint = tr("l.skill") .. ", " .. tr("u.lv", skill.Level or 1)
                if cname then hint = cname .. " · " .. hint end
                add(list, sid, name, hint, cname)
            end
        end
    end
end

kinds["character-skill"] = function(tr, values)
    local list, seen = {}, {}
    local targetId = num(values and values.target)
    if targetId then
        local ch = XMVCA.XCharacter:GetCharacter(targetId)
        if ch then
            collectCharacterSkills(list, seen, ch, tr, false)
            return list
        end
    end
    for _, ch in ipairs(XMVCA.XCharacter:GetOwnCharacterList()) do
        collectCharacterSkills(list, seen, ch, tr, true)
    end
    return list
end

local function resonanceContext(values)
    local equipId = num(values and values.record)
    local equip = equipId and XMVCA.XEquip:GetEquip(equipId) or nil
    local slot = num(values and values.slot) or 1
    local charId = num(values and values.character) or (equip and equip.CharacterId > 0 and equip.CharacterId or 0)
    return equipId, equip, slot, charId
end

local function resonancePreview(list, equipId, charId, slot, wantType, label)
    if not equipId then return false end
    local ok, infos = pcall(XMVCA.XEquip.GetResonancePreviewSkillInfoList, XMVCA.XEquip, equipId, charId, slot)
    if not ok or not infos then return false end
    local seen = {}
    for _, info in ipairs(infos) do
        if info and info.Type == wantType and info.Id and not seen[info.Id] then
            seen[info.Id] = true
            local name = info.Name and info.Name ~= "" and info.Name or info.Description
            add(list, info.Id, name, label, info.Description)
        end
    end
    return #list > 0
end

kinds["resonance-attrib"] = function(tr, values)
    local list = {}
    local equipId, _, slot, charId = resonanceContext(values)
    if resonancePreview(list, equipId, charId, slot, XEnumConst.EQUIP.RESONANCE_TYPE.ATTRIB, tr("l.attrib")) then
        return list
    end
    local ok, cfgs = pcall(XAttribConfigs.GetAttribGroupTemplates)
    if ok and cfgs then
        for id, cfg in pairs(cfgs) do
            local name = cfg.Name and cfg.Name ~= "" and cfg.Name or cfg.Description
            add(list, id, name, tr("l.attrib"), cfg.Description)
        end
    end
    return list
end

kinds["resonance-skill"] = function(tr, values)
    local list = {}
    local equipId, _, slot, charId = resonanceContext(values)
    if charId > 0 and resonancePreview(list, equipId, charId, slot, XEnumConst.EQUIP.RESONANCE_TYPE.CHARACTER_SKILL, tr("l.skill")) then
        return list
    end
    return kinds["character-skill"](tr, charId > 0 and {target = tostring(charId)} or nil)
end

kinds["weapon-skill"] = function(tr, values)
    local list = {}
    local equipId, _, slot, charId = resonanceContext(values)
    if charId > 0 and resonancePreview(list, equipId, charId, slot, XEnumConst.EQUIP.RESONANCE_TYPE.WEAPON_SKILL, tr("l.skill")) then
        return list
    end
    local ok, cfgs = pcall(XMVCA.XEquip.GetConfigWeaponSkill, XMVCA.XEquip)
    if ok and cfgs then
        for id, cfg in pairs(cfgs) do
            add(list, id, cfg.Name, tr("l.skill"), cfg.Description)
        end
    end
    return list
end

local function collectCubSkills(list, seen, cub, tr, includeCubName)
    if not cub then return end
    local cname = includeCubName and cub:GetName() or nil
    local function scanGroups(groups)
        if not groups then return end
        for _, grp in pairs(groups) do
            local ids = grp.GetSkillIdList and grp:GetSkillIdList() or nil
            if ids then
                for _, sid in pairs(ids) do
                    if sid and sid > 0 and not seen[sid] then
                        local ok, info = pcall(XPartnerConfigs.GetPartnerSkillInfoByIdAndLevel, sid, 1)
                        if ok and info and info.Name and info.Name ~= "" then
                            seen[sid] = true
                            local hint = cname and (cname .. " · " .. tr("l.skill")) or tr("l.skill")
                            add(list, sid, info.Name, hint, cname)
                        end
                    end
                end
            elseif grp.GetActiveSkillId then
                local sid = grp:GetActiveSkillId()
                if sid and sid > 0 and not seen[sid] then
                    local ok, info = pcall(XPartnerConfigs.GetPartnerSkillInfoByIdAndLevel, sid, 1)
                    if ok and info and info.Name and info.Name ~= "" then
                        seen[sid] = true
                        local hint = cname and (cname .. " · " .. tr("l.skill")) or tr("l.skill")
                        add(list, sid, info.Name, hint, cname)
                    end
                end
            end
        end
    end
    if cub.GetMainSkillGroupList then scanGroups(cub:GetMainSkillGroupList()) end
    if cub.GetPassiveSkillGroupList then scanGroups(cub:GetPassiveSkillGroupList()) end
end

kinds["cub-skill"] = function(tr, values)
    local list, seen = {}, {}
    local cubId = num(values and values.record)
    local cubs = XDataCenter.PartnerManager.GetPartnerOverviewDataList(nil, nil, false) or {}
    if cubId then
        for _, cub in pairs(cubs) do
            if cub.Id == cubId then
                collectCubSkills(list, seen, cub, tr, false)
                return list
            end
        end
    end
    for _, cub in pairs(cubs) do
        collectCubSkills(list, seen, cub, tr, true)
    end
    return list
end

-- Scoped kinds depend on sibling fields (character, equip record, slot, cub), so build fresh per search.
local scoped = {
    ["character-skill"] = true,
    ["resonance-attrib"] = true,
    ["resonance-skill"] = true,
    ["weapon-skill"] = true,
    ["cub-skill"] = true,
}

function Lookup.Reset() cache = {} end

local function entries(kind, tr, values)
    if not scoped[kind] and cache[kind] then return cache[kind] end
    local ok, list = pcall(kinds[kind], tr, values)
    if not ok then
        local log = G("XLog")
        if log then log.Warning("[AscNetMenu] name list '" .. kind .. "' failed: " .. tostring(list)) end
        list = {}
    end
    table.sort(list, function(a, b) return a.id < b.id end)
    if not scoped[kind] then cache[kind] = list end
    return list
end

-- Up to LIMIT entries: the exact id first, then names containing the query (case-insensitive, by id order).
function Lookup.Search(kind, query, tr, values)
    local text = tostring(query or ""):match("^%s*(.-)%s*$"):lower()
    local found = {}
    if text == "" or not kinds[kind] then return found end
    local number = tonumber(text:match("^%d+$"))
    for _, entry in ipairs(entries(kind, tr, values)) do
        if not number and #found >= LIMIT then break end
        if entry.id == number then
            table.insert(found, 1, entry)
        elseif #found < LIMIT and entry.key:find(text, 1, true) then
            found[#found + 1] = entry
        end
    end
    while #found > LIMIT do found[#found] = nil end
    return found
end

return Lookup
