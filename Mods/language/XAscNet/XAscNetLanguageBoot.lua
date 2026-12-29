-- Language boot: starts both halves and adds their screen to the main screen's second menu.
require("XAscNet/XAscNetRegionLang") -- first: it starts itself here when nothing loaded it earlier
local Auto = require("XAscNet/XAscNetAutoTranslate")
local XAscNetSubMenu = require("XAscNet/XAscNetSubMenu")
local I18n = require("XAscNet/XAscNetI18n")
local TEXT = require("XAscNet/XAscNetLanguageText")

local ok, err = pcall(XAscNetSubMenu.Add, {
    key = "language", skipId = 990005, title = I18n.Pick(TEXT.title), subtitle = "AscNet",
    icon = "Assets/Product/Texture/Atlas/UiMain/UiMainIconLogoCartoon.png",
    open = function() require("XAscNet/XAscNetLanguageScreen").Open() end,
})
if not ok then XLog.Error("Language: no second-menu entry: " .. tostring(err)) end
ok, err = pcall(Auto.Start)
if not ok then XLog.Error("Language: the translator did not start: " .. tostring(err)) end
