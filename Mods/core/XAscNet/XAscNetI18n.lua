-- Shared 5-language helper for AscNet client mods (en, ja, ko, zh-CN, zh-TW).
-- Uses XOverseaManager when available and falls back to English.
local I18n = {}

function I18n.Language()
    local region = rawget(_G, "XOverseaManager")
    if region then
        local ok, lang = pcall(function()
            if region.IsTWRegion() then return "zh-TW" end
            if region.IsKRRegion() then return "ko" end
            if region.IsJPRegion() then return "ja" end
            if region.IsENRegion() then return "en" end
            if region.IsOverSeaRegion() then return "en" end
            return "zh-CN"
        end)
        if ok and type(lang) == "string" then
            return lang
        end
    end
    return "en"
end

function I18n.Pick(entry, lang)
    if type(entry) ~= "table" then
        return tostring(entry or "")
    end
    local target = lang or I18n.Language()
    return entry[target] or entry.en or ""
end

function I18n.Translator(dict, lang)
    return function(key, ...)
        local entry = dict and dict[key]
        local text = entry and I18n.Pick(entry, lang) or tostring(key or "")
        if select("#", ...) > 0 then
            local ok, formatted = pcall(string.format, text, ...)
            if ok then return formatted end
        end
        return text
    end
end

return I18n
