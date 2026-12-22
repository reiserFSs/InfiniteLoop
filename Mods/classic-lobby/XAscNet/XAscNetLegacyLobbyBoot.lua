local manager = XLuaUiManager
if type(manager) ~= "table" or type(manager.New) ~= "function" or type(manager.Register) ~= "function" then
    return
end

local hookKey = "AscNetLegacyLobby"
if rawget(manager, hookKey) then return end

local state = {}
manager[hookKey] = state

local legacyPath = "XUi/XUiMain/Legacy/XUiMain"
local panelPath = "XUi/XUiSceneSettingMain/XScenePanelSkin"
local preference = "AscNet.ClassicLobby"
local entry = -490001
local panelNames = {
    "PanelRightTop", "PanelRightMid", "PanelRightBottom",
    "PanelLeftTop", "PanelLeftBottom", "PanelOther",
    "PanelRightMidSecond", "PanelLeftCalendar", "PanelVideo",
}

local function isJapanese()
    return XOverseaManager and XOverseaManager.IsJPRegion and XOverseaManager.IsJPRegion()
end

local function enabled()
    return CS.UnityEngine.PlayerPrefs.GetInt(preference, 0) == 1
end

local function setEnabled(value)
    CS.UnityEngine.PlayerPrefs.SetInt(preference, value and 1 or 0)
    CS.UnityEngine.PlayerPrefs.Save()
end

local function note(message)
    if XLog and XLog.Debug then XLog.Debug("[Classic lobby] " .. message) end
end

local function classicAssetDirectory()
    return CS.UnityEngine.Application.persistentDataPath .. "/cradle/classic-lobby-1824259-isolated/"
end

local function hasClassicAssetFiles()
    return CS.System.IO.File.Exists(classicAssetDirectory() .. "bundles.txt")
end

local function unloadClassicAssets()
    for _, bundle in pairs(state.bundles or {}) do
        if not XTool.UObjIsNil(bundle) then bundle:Unload(false) end
    end
    state.bundles = nil
    state.prefab = nil
end

local function loadClassicPrefab()
    if state.prefab then return state.prefab end
    local directory = classicAssetDirectory()
    local root = "825ed38c271a1c9d.uab"
    state.bundles = state.bundles or {}
    for file in string.gmatch(CS.System.IO.File.ReadAllText(directory .. "bundles.txt"), "[0-9a-f]+%.uab") do
        if not state.bundles[file] then
            local bundle = CS.UnityEngine.AssetBundle.LoadFromFile(directory .. file)
            if not bundle or XTool.UObjIsNil(bundle) then
                unloadClassicAssets()
                return nil
            end
            state.bundles[file] = bundle
        end
    end
    local bundle = state.bundles[root]
    if not bundle or XTool.UObjIsNil(bundle) then return nil end
    state.prefab = bundle:LoadAsset("assets/product/ui/prefab/uimain.prefab", typeof(CS.UnityEngine.GameObject))
    return state.prefab
end

local function forward(original, overrides)
    return setmetatable(overrides, {
        __index = function(_, key)
            local value = original[key]
            if type(value) == "function" then
                return function(_, ...) return value(original, ...) end
            end
            return value
        end,
    })
end

local function mountClassicPrefab(proxy)
    local prefab = loadClassicPrefab()
    if not prefab or XTool.UObjIsNil(prefab) then return nil end
    local parent = proxy.Ui.Transform
    local stockChildren = {}
    for i = 0, parent.childCount - 1 do
        stockChildren[#stockChildren + 1] = parent:GetChild(i).gameObject
    end
    local clone = CS.UnityEngine.Object.Instantiate(prefab, parent, false)
    clone:SetActive(false)
    local bindings = {Transform = clone.transform, GameObject = clone}
    XTool.InitUiObject(bindings)
    local function findGameObject(_, name)
        local object = bindings[name]
        if not object or XTool.UObjIsNil(object) then
            local child = clone.transform:Find(name)
            return child and child.gameObject or nil
        end
        local ok, go = pcall(function() return object.gameObject end)
        return ok and go or object
    end
    local function findComponent(_, name, componentType)
        local object = findGameObject(nil, name)
        if object and not XTool.UObjIsNil(object) then
            return object:GetComponent(componentType)
        end
    end
    local wrapped = forward(proxy, {
        Ui = forward(proxy.Ui, {GameObject = clone, Transform = clone.transform}),
        FindGameObject = findGameObject,
        FindComponent = findComponent,
        FindTransform = function(_, name)
            local object = findGameObject(nil, name)
            return object and object.transform or nil
        end,
    })
    return wrapped, clone, stockChildren
end

local function hasLegacyPanels(proxy)
    for _, name in ipairs(panelNames) do
        local found = proxy:FindGameObject(name)
        if not found or XTool.UObjIsNil(found) then return false end
    end
    return true
end

local function getLegacyClass()
    if state.class then return state.class end
    if state.checked then return nil end
    state.checked = true

    local register = manager.Register
    local detached
    manager.Register = function(base, name)
        if name ~= "UiMain" then return register(base, name) end
        detached = XClass(base or XLuaUi, name)
        return detached
    end
    local ok, result = pcall(require, legacyPath)
    manager.Register = register
    if not ok or result ~= detached or type(detached) ~= "table" or type(detached.New) ~= "function" then
        note("The bundled legacy controller could not be loaded.")
        return nil
    end
    state.class = detached
    return detached
end

local function setVisible(control, visible)
    if control and not XTool.UObjIsNil(control) then
        control.gameObject:SetActiveEx(visible)
    end
end

local function addPickerEntry(panel)
    if state.pickerChecked then return end
    if not panel then
        local ok, loaded = pcall(require, panelPath)
        if not ok then return end
        panel = loaded
    end
    if type(panel) ~= "table" then return end
    if type(GetClassVirtualTable) == "function" then
        panel = GetClassVirtualTable(panel) or panel
    end
    for _, method in ipairs({
        "GetSortedSkinIdList", "OnDynamicTableEvent", "SetSkinPreview", "ClearSkinPreview",
        "RefreshSkinDisplay", "RefreshSyncBtnState", "OnBtnSyncMainSceneClick",
    }) do
        if type(panel[method]) ~= "function" then return end
    end

    state.pickerChecked = true
    local title = isJapanese() and "4.9 ロビー" or "4.9 Lobby"
    local missing = isJapanese() and "旧ロビー用の部品がありません" or "Classic lobby assets are unavailable"
    local apply = isJapanese() and "適用" or "Apply"
    local disable = isJapanese() and "解除" or "Remove"

    local sorted = panel.GetSortedSkinIdList
    panel.GetSortedSkinIdList = function(self, ...)
        local result = { entry }
        for _, id in ipairs(sorted(self, ...)) do
            if id ~= entry then result[#result + 1] = id end
        end
        return result
    end

    local display = panel.RefreshSkinDisplay
    panel.RefreshSkinDisplay = function(self, ...)
        if self.CurSelectedSkinId ~= entry then return display(self, ...) end
        self.TxtSceneName.text = title
    end

    local buttons = panel.RefreshSyncBtnState
    panel.RefreshSyncBtnState = function(self, ...)
        if self.CurSelectedSkinId ~= entry then
            if self._AscNetLegacyPreviewButton ~= nil then
                setVisible(self.BtnEffectPreview, self._AscNetLegacyPreviewButton)
                self._AscNetLegacyPreviewButton = nil
            end
            return buttons(self, ...)
        end
        if self.BtnEffectPreview and self._AscNetLegacyPreviewButton == nil then
            self._AscNetLegacyPreviewButton = self.BtnEffectPreview.gameObject.activeSelf
        end
        setVisible(self.BtnEffectPreview, false)
        setVisible(self.BtnLinkApply, false)
        setVisible(self.BtnGet, false)
        setVisible(self.BtnSyncMainScene, true)
        self.BtnSyncMainScene:SetName(enabled() and disable or state.available and apply or missing)
        self.BtnSyncMainScene:SetButtonState((enabled() or state.available) and 0 or 3)
    end

    local preview = panel.SetSkinPreview
    panel.SetSkinPreview = function(self, id, ...)
        if id == entry then return end
        return preview(self, id, ...)
    end

    local event = panel.OnDynamicTableEvent
    panel.OnDynamicTableEvent = function(self, action, index, grid, ...)
        if not self.SkinIdList or self.SkinIdList[index] ~= entry then
            return event(self, action, index, grid, ...)
        end
        if action == DYNAMIC_DELEGATE_EVENT.DYNAMIC_GRID_ATINDEX then
            grid:RefreshDisplay(self:GetDisplayMainUiSkinId())
            grid.TxSceneName.text = title
            setVisible(grid.Lock, not state.available and not enabled())
            setVisible(grid.Red, false)
            setVisible(grid.TagUse, state.active)
            grid:SetSelect(index == self.CurSelectedSkinIndex)
            if index == self.CurSelectedSkinIndex then self.CurSelectedSkinGrid = grid end
        elseif action == DYNAMIC_DELEGATE_EVENT.DYNAMIC_GRID_TOUCHED then
            if self.CurSelectedSkinGrid and self.CurSelectedSkinGrid ~= grid then
                self.CurSelectedSkinGrid:SetSelect(false)
            end
            self.CurSelectedSkinIndex = index
            self.CurSelectedSkinId = entry
            self.CurSelectedSkinGrid = grid
            grid:SetSelect(true)
            self:RefreshSkinDisplay()
            self:RefreshSyncBtnState()
            self:ClearSkinPreview()
        else
            return event(self, action, index, grid, ...)
        end
    end

    local sync = panel.OnBtnSyncMainSceneClick
    panel.OnBtnSyncMainSceneClick = function(self, ...)
        if self.CurSelectedSkinId ~= entry then return sync(self, ...) end
        local requested = not enabled()
        if requested and not state.available then return end
        if type(manager.CloseWithCallback) ~= "function" or type(manager.PopAllThenOpen) ~= "function" then return end
        if requested and not state.stockHasLegacyPanels then
            local ok, prefab = pcall(loadClassicPrefab)
            if not ok or not prefab or XTool.UObjIsNil(prefab) then
                unloadClassicAssets()
                note("The classic lobby could not be prepared.")
                return
            end
        end
        manager.CloseWithCallback("UiSceneSettingMain", function()
            state.requested = requested
            local ok, failure = pcall(manager.PopAllThenOpen, "UiMain")
            if not ok then
                state.requested = nil
                note("The lobby transition could not open: " .. tostring(failure))
            end
        end)
    end
end

local function activateWhenReady(instance, proxy, clone, stockChildren, createStock)
    local callbacks, completed, originals = {}, {}, {}
    local stock
    for _, method in ipairs({"OnAwakeUi", "OnStartUi", "OnEnableUi"}) do
        local original = instance[method]
        originals[method] = original
        rawset(instance, method, function(self, ...)
            if stock then return stock[method](stock, ...) end
            local args = table.pack(...)
            callbacks[#callbacks + 1] = {method, args}
            local ok, failure = pcall(original, self, ...)
            if not ok then
                state.requested = nil
                state.active = false
                if clone then CS.UnityEngine.Object.Destroy(clone) end
                unloadClassicAssets()
                note("Could not initialize the classic lobby: " .. tostring(failure))
                stock = createStock()
                proxy:SetLuaTable(stock)
                for _, callback in ipairs(callbacks) do
                    local replayOk, replayError = pcall(stock[callback[1]], stock,
                        table.unpack(callback[2], 1, callback[2].n))
                    if not replayOk then note("Could not reopen the regular lobby: " .. tostring(replayError)) end
                end
                return
            end
            completed[method] = true
            if completed.OnAwakeUi and completed.OnStartUi and completed.OnEnableUi then
                if clone then clone:SetActive(true) end
                for _, child in ipairs(stockChildren or {}) do child:SetActive(false) end
                if not enabled() then setEnabled(true) end
                state.requested = nil
                state.active = true
                for key, implementation in pairs(originals) do rawset(instance, key, implementation) end
                note("Using the bundled legacy lobby.")
            end
        end)
    end
end

local function createLobby(name, proxy, createStock)
    if not proxy then return end
    state.active = false
    local ok, valid = pcall(hasLegacyPanels, proxy)
    state.stockHasLegacyPanels = ok and valid
    state.available = (state.stockHasLegacyPanels or hasClassicAssetFiles()) and getLegacyClass() ~= nil
    local requested = state.requested
    if requested == false then
        state.requested = nil
        setEnabled(false)
        unloadClassicAssets()
        return
    end
    if not state.available or not (requested or enabled()) then
        state.requested = nil
        return
    end

    local mounted, clone, stockChildren
    if not state.stockHasLegacyPanels then
        local loaded, wrapped, newRoot, children = pcall(mountClassicPrefab, proxy)
        if loaded and wrapped then
            mounted, clone, stockChildren = wrapped, newRoot, children
            ok, valid = pcall(hasLegacyPanels, mounted)
        else
            ok, valid = false, false
            if not loaded then note("Could not load the classic lobby: " .. tostring(wrapped)) end
        end
    end
    if ok and valid then
        local created, instance = pcall(state.class.New, name, mounted or proxy)
        if created and instance then
            activateWhenReady(instance, proxy, clone, stockChildren, createStock)
            return instance
        elseif not created then
            note("Could not create the classic lobby: " .. tostring(instance))
        end
    end
    if clone then CS.UnityEngine.Object.Destroy(clone) end
    unloadClassicAssets()
    state.requested = nil
end

local function bindLobbyClass(class)
    if type(class) ~= "table" or type(class.New) ~= "function" or state.bound == class then return end
    state.bound = class
    local fallback = class.New
    class.New = function(name, proxy, ...)
        local args = table.pack(...)
        local function createStock()
            return fallback(name, proxy, table.unpack(args, 1, args.n))
        end
        return createLobby(name, proxy, createStock) or createStock()
    end
end

local register = manager.Register
manager.Register = function(base, name)
    local class = register(base, name)
    if name == "UiMain" then bindLobbyClass(class) end
    return class
end
if type(manager.GetUiClass) == "function" then bindLobbyClass(manager.GetUiClass("UiMain")) end
local function protectActivityButtonLifecycle()
    local ok, button = pcall(require, "XUi/XUiMain/XUiChildItem/XUiGridActivityButton")
    if not ok or type(button) ~= "table" then return end
    local methods = type(GetClassVirtualTable) == "function" and GetClassVirtualTable(button) or button
    for _, name in ipairs({"InitEvent", "OnRelease"}) do
        local original = methods[name]
        if type(original) == "function" then
            methods[name] = function(self, ...)
                if self.Config then return original(self, ...) end
            end
        end
    end
end

protectActivityButtonLifecycle()
addPickerEntry()
return { InstallPicker = addPickerEntry }
