-- Main-thread camera, freeze-time, and HUD-hide controller loaded by lucia's Lua bridge.
-- Hotkeys work even when the ImGui overlay is disabled:
--   Ctrl+Shift+H : toggle Hide HUD
--   Ctrl+Shift+C : toggle Free Camera
--   Ctrl+Shift+P : toggle Freeze Time
-- Free-camera controls (active while Free Camera is on and the ImGui overlay is hidden):
--   WASD move, E/Space up, Q/C down, Left Shift fast (3x), Left Alt slow (0.25x),
--   RMB drag look (works with locked or unlocked cursor), Scroll FOV (10-140),
--   Ctrl+Scroll speed, Z/X roll, R level roll, Backspace reset pose.
local CS = rawget(_G, "CS")
local typeof = rawget(_G, "typeof")
local XLuaUiManager = rawget(_G, "XLuaUiManager")
if not (CS and typeof and XLuaUiManager and XLuaUiManager.New) then return "pending" end
local U = CS.UnityEngine
if not (U and U.GameObject and U.Camera and U.Input and U.Time and U.KeyCode and CS.XLuaBehaviour) then
    return "pending"
end

local box = rawget(_G, "__lucia_camera")
if type(box) ~= "table" then
    box = {}
    rawset(_G, "__lucia_camera", box)
end
if box.installed then return "OK lua camera/HUD helper: installed" end

local KeyCode = U.KeyCode
local Input = U.Input
local Time = U.Time
local Vector3 = U.Vector3
local Quaternion = U.Quaternion
local RenderMode = U.RenderMode
local Cursor = U.Cursor
local CursorLockMode = U.CursorLockMode

local okBrain, BrainT = pcall(function() return typeof(CS.Cinemachine.CinemachineBrain) end)
if not okBrain then BrainT = nil end
local okBrain3, Brain3T = pcall(function() return typeof(CS.Unity.Cinemachine.CinemachineBrain) end)
if not okBrain3 then Brain3T = nil end
local okCtrl, CtrlT = pcall(function() return typeof(CS.XCameraController) end)
if not okCtrl then CtrlT = nil end
local okGyro, GyroT = pcall(function() return typeof(CS.XCameraGyroController) end)
if not okGyro then GyroT = nil end

local st = {
    hideHud = false,
    freeCam = false,
    freezeTime = false,
    speed = 8.0,
    overlayVisible = false,
    appliedRev = -1,
    appliedReset = nil,
    -- Per-field dirty flags for hotkey / Ctrl+Scroll / auto-disengage changes
    dirtyHide = false,
    dirtyCam = false,
    dirtyFreeze = false,
    dirtySpeed = false,
    -- HUD hide state
    hiddenUiCam = nil,
    hiddenCanvases = {},
    nextCanvasScan = 0,
    -- Time freeze state
    timeFrozen = false,
    savedTimeScale = 1.0,
    freezeScene = "",
    -- Free camera state
    cam = nil,
    origPos = nil,
    origRot = nil,
    origFov = nil,
    disabledDrivers = {},
    pos = nil,
    yaw = 0.0,
    pitch = 0.0,
    roll = 0.0,
    fov = 60.0,
    dragging = false,
    lastMouseX = 0.0,
    lastMouseY = 0.0,
    skipMoveFrames = 0,
    lastError = "",
    -- Persistent helper GameObject
    go = nil,
    beh = nil,
}
box.st = st

local function isAlive(obj)
    if obj == nil then return false end
    local ok, eq = pcall(function() return obj:Equals(nil) end)
    return ok and not eq
end

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function normalizeAngle(a)
    while a > 180.0 do a = a - 360.0 end
    while a < -180.0 do a = a + 360.0 end
    return a
end

local function currentSceneName()
    local ok, name = pcall(function()
        local sm = U.SceneManagement and U.SceneManagement.SceneManager
        return sm and sm.GetActiveScene().name or ""
    end)
    return (ok and type(name) == "string") and name or ""
end

local function restoreHud()
    if isAlive(st.hiddenUiCam) then
        pcall(function() st.hiddenUiCam.enabled = true end)
    end
    st.hiddenUiCam = nil
    local uiMgr = CS.XUiManager and CS.XUiManager.Instance
    local curUiCam = uiMgr and uiMgr.UiCamera
    if isAlive(curUiCam) and not curUiCam.enabled then
        pcall(function() curUiCam.enabled = true end)
    end
    for id, canvas in pairs(st.hiddenCanvases) do
        if isAlive(canvas) then
            pcall(function() canvas.enabled = true end)
        end
        st.hiddenCanvases[id] = nil
    end
end

local function hideOverlayCanvases()
    if not RenderMode then return end
    local ok, canvases = pcall(function() return U.Resources.FindObjectsOfTypeAll(typeof(U.Canvas)) end)
    if not (ok and canvases) then return end
    for i = 0, canvases.Length - 1 do
        local canvas = canvases[i]
        if isAlive(canvas) and canvas.isRootCanvas and canvas.enabled
            and canvas.renderMode == RenderMode.ScreenSpaceOverlay
            and canvas.gameObject.scene:IsValid() then
            local t = canvas.transform
            local underUiRoot = false
            while t do
                if t.name == "UiRoot" then underUiRoot = true; break end
                t = t.parent
            end
            if underUiRoot then
                local id = canvas:GetInstanceID()
                st.hiddenCanvases[id] = canvas
                canvas.enabled = false
            end
        end
    end
end

local function applyHudState()
    if not st.hideHud then
        if st.hiddenUiCam ~= nil or next(st.hiddenCanvases) ~= nil then
            restoreHud()
        end
        return
    end
    local uiMgr = CS.XUiManager and CS.XUiManager.Instance
    local uiCam = uiMgr and uiMgr.UiCamera
    if isAlive(uiCam) then
        if st.hiddenUiCam ~= uiCam then
            if isAlive(st.hiddenUiCam) then
                pcall(function() st.hiddenUiCam.enabled = true end)
            end
            st.hiddenUiCam = uiCam
        end
        if uiCam.enabled then
            uiCam.enabled = false
        end
    end
    local now = Time.unscaledTime
    if now >= st.nextCanvasScan then
        st.nextCanvasScan = now + 0.5
        hideOverlayCanvases()
    end
end

local function applyFreezeState()
    if st.freezeTime then
        local scene = currentSceneName()
        if not st.timeFrozen then
            -- Preserve 0.0 when already paused (e.g. fight pause menu), otherwise normalize to 1.0 on resume
            -- so transient Matrix slow-motion never sticks after unfreezing.
            local cur = Time.timeScale
            st.savedTimeScale = (cur ~= nil and cur <= 0.001) and 0.0 or 1.0
            st.freezeScene = scene
            st.timeFrozen = true
        elseif st.freezeScene ~= "" and scene ~= "" and scene ~= st.freezeScene then
            -- Scene changed while frozen: disengage and restore normal speed.
            st.freezeTime = false
            st.timeFrozen = false
            st.dirtyFreeze = true
            Time.timeScale = 1.0
            return
        end
        if Time.timeScale ~= 0.0 then
            if Time.timeScale > 0.001 then
                st.savedTimeScale = 1.0
            end
            Time.timeScale = 0.0
        end
    elseif st.timeFrozen then
        Time.timeScale = st.savedTimeScale
        st.timeFrozen = false
        st.freezeScene = ""
    end
end

local function isUsableCamera(cam)
    if not isAlive(cam) then return false end
    if not cam.enabled or not cam.gameObject.activeInHierarchy then return false end
    if cam.orthographic then return false end
    if isAlive(cam.targetTexture) then return false end
    local name = cam.name or ""
    if name == "UiCamera" or name == "CameraClearScreen" or string.find(name, "MiniMap") then
        return false
    end
    return true
end

local function pickCamera()
    -- Prefer the active combat or Babylonia camera when live.
    local ok1, fightCam = pcall(function()
        local xcam = CS.XRLManager and CS.XRLManager.Camera
        return xcam and xcam.Camera
    end)
    if ok1 and isUsableCamera(fightCam) then return fightCam end

    local ok2, bwCam = pcall(function()
        local mgr = CS.StatusSyncFight and CS.StatusSyncFight.XFightRLManager
        local xcam = mgr and mgr.Camera
        return xcam and xcam.Camera
    end)
    if ok2 and isUsableCamera(bwCam) then return bwCam end

    local mainCam = U.Camera.main
    if isUsableCamera(mainCam) then return mainCam end

    local cams = U.Camera.allCameras
    local best, bestDepth = nil, -1e9
    for i = 0, cams.Length - 1 do
        local c = cams[i]
        if isUsableCamera(c) and c.depth >= bestDepth then
            best = c
            bestDepth = c.depth
        end
    end
    return best
end

local function disableDriverOn(go, compType)
    if not (compType and isAlive(go)) then return end
    local ok, comp = pcall(function() return go:GetComponent(compType) end)
    if ok and isAlive(comp) and comp.enabled then
        comp.enabled = false
        st.disabledDrivers[#st.disabledDrivers + 1] = comp
    end
end

local function releaseFreeCam()
    local cam = st.cam
    st.cam = nil
    st.dragging = false
    for i = #st.disabledDrivers, 1, -1 do
        local comp = st.disabledDrivers[i]
        if isAlive(comp) then
            pcall(function() comp.enabled = true end)
        end
        st.disabledDrivers[i] = nil
    end
    if isAlive(cam) then
        pcall(function()
            if st.origPos then cam.transform.position = st.origPos end
            if st.origRot then cam.transform.rotation = st.origRot end
            if st.origFov then cam.fieldOfView = st.origFov end
        end)
    end
    st.origPos, st.origRot, st.origFov = nil, nil, nil
    st.pos = nil
end

local function resetFreeCamPose()
    if not (isAlive(st.cam) and st.origPos and st.origRot) then return end
    local e = st.origRot.eulerAngles
    st.pos = Vector3(st.origPos.x, st.origPos.y, st.origPos.z)
    st.pitch = clamp(normalizeAngle(e.x), -89.0, 89.0)
    st.yaw = normalizeAngle(e.y)
    st.roll = normalizeAngle(e.z)
    st.fov = st.origFov or st.cam.fieldOfView
end

local function acquireFreeCam()
    local cam = pickCamera()
    if not cam then
        st.lastError = "no active 3D camera found"
        st.freeCam = false
        st.dirtyCam = true
        return false
    end
    st.lastError = ""
    st.cam = cam
    local tr = cam.transform
    local p = tr.position
    local r = tr.rotation
    st.origPos = Vector3(p.x, p.y, p.z)
    st.origRot = Quaternion(r.x, r.y, r.z, r.w)
    st.origFov = cam.fieldOfView
    st.disabledDrivers = {}
    disableDriverOn(cam.gameObject, BrainT)
    disableDriverOn(cam.gameObject, Brain3T)
    disableDriverOn(cam.gameObject, CtrlT)
    disableDriverOn(cam.gameObject, GyroT)
    local parent = tr.parent
    if isAlive(parent) then
        disableDriverOn(parent.gameObject, BrainT)
        disableDriverOn(parent.gameObject, Brain3T)
        disableDriverOn(parent.gameObject, CtrlT)
        disableDriverOn(parent.gameObject, GyroT)
    end
    st.skipMoveFrames = 2
    resetFreeCamPose()
    return true
end

local function stepFreeCam()
    if not st.freeCam then
        if st.cam ~= nil then releaseFreeCam() end
        return
    end
    if not st.cam then
        if not acquireFreeCam() then return end
    elseif not isAlive(st.cam) or not st.cam.enabled or not st.cam.gameObject.activeInHierarchy then
        -- Camera was destroyed or deactivated by a scene change: disengage cleanly.
        releaseFreeCam()
        st.freeCam = false
        st.dirtyCam = true
        return
    end

    local dt = Time.unscaledDeltaTime
    if dt <= 0 or dt > 0.25 then dt = 0.016 end
    local tr = st.cam.transform

    if not st.overlayVisible then
        -- Right-mouse drag look: when PGR locks the cursor (PC combat / Babylonia), Input.mousePosition
        -- stays frozen at screen center, so read GetAxisRaw("Mouse X"/"Mouse Y") instead.
        local locked = Cursor and CursorLockMode and Cursor.lockState == CursorLockMode.Locked
        if Input.GetMouseButtonDown(1) then
            local mp = Input.mousePosition
            st.lastMouseX, st.lastMouseY = mp.x, mp.y
            st.dragging = true
        elseif Input.GetMouseButtonUp(1) then
            st.dragging = false
        end
        if st.dragging and Input.GetMouseButton(1) then
            if locked then
                local ax = Input.GetAxisRaw("Mouse X") or 0.0
                local ay = Input.GetAxisRaw("Mouse Y") or 0.0
                local sens = 2.5
                st.yaw = normalizeAngle(st.yaw + ax * sens)
                st.pitch = clamp(st.pitch - ay * sens, -89.0, 89.0)
            else
                local mp = Input.mousePosition
                local dx = mp.x - st.lastMouseX
                local dy = mp.y - st.lastMouseY
                st.lastMouseX, st.lastMouseY = mp.x, mp.y
                local sens = 0.18
                st.yaw = normalizeAngle(st.yaw + dx * sens)
                st.pitch = clamp(st.pitch - dy * sens, -89.0, 89.0)
            end
        elseif st.dragging then
            st.dragging = false
        end

        local ctrl = Input.GetKey(KeyCode.LeftControl) or Input.GetKey(KeyCode.RightControl)

        -- Scroll wheel: FOV, or Ctrl+Scroll for fly speed
        local scroll = Input.mouseScrollDelta.y
        if scroll and math.abs(scroll) > 0.001 then
            if ctrl then
                local factor = scroll > 0 and 1.2 or (1.0 / 1.2)
                st.speed = clamp(st.speed * factor, 0.5, 100.0)
                st.dirtySpeed = true
            else
                st.fov = clamp(st.fov - scroll * 3.0, 10.0, 140.0)
            end
        end

        -- Skip keyboard movement/roll/reset on activation frames and whenever Ctrl is held (hotkey chords).
        if st.skipMoveFrames > 0 then
            st.skipMoveFrames = st.skipMoveFrames - 1
        elseif not ctrl then
            if Input.GetKey(KeyCode.Z) then st.roll = normalizeAngle(st.roll + 45.0 * dt) end
            if Input.GetKey(KeyCode.X) then st.roll = normalizeAngle(st.roll - 45.0 * dt) end
            if Input.GetKeyDown(KeyCode.R) then st.roll = 0.0 end
            if Input.GetKeyDown(KeyCode.Backspace) then resetFreeCamPose() end

            tr.rotation = Quaternion.Euler(st.pitch, st.yaw, st.roll)

            local mult = 1.0
            if Input.GetKey(KeyCode.LeftShift) or Input.GetKey(KeyCode.RightShift) then mult = 3.0 end
            if Input.GetKey(KeyCode.LeftAlt) or Input.GetKey(KeyCode.RightAlt) then mult = 0.25 end
            local step = st.speed * mult * dt

            local fwd = tr.forward
            local right = tr.right
            local mx, my, mz = 0.0, 0.0, 0.0
            if Input.GetKey(KeyCode.W) then mx, my, mz = mx + fwd.x, my + fwd.y, mz + fwd.z end
            if Input.GetKey(KeyCode.S) then mx, my, mz = mx - fwd.x, my - fwd.y, mz - fwd.z end
            if Input.GetKey(KeyCode.D) then mx, my, mz = mx + right.x, my + right.y, mz + right.z end
            if Input.GetKey(KeyCode.A) then mx, my, mz = mx - right.x, my - right.y, mz - right.z end
            if Input.GetKey(KeyCode.E) or Input.GetKey(KeyCode.Space) then my = my + 1.0 end
            if Input.GetKey(KeyCode.Q) or Input.GetKey(KeyCode.C) then my = my - 1.0 end
            local len = math.sqrt(mx * mx + my * my + mz * mz)
            if len > 0.0001 then
                local inv = step / len
                st.pos = Vector3(st.pos.x + mx * inv, st.pos.y + my * inv, st.pos.z + mz * inv)
            end
        end
    else
        st.dragging = false
    end

    tr.rotation = Quaternion.Euler(st.pitch, st.yaw, st.roll)
    tr.position = st.pos
    st.cam.fieldOfView = st.fov
end

local function checkHotkeys()
    if st.overlayVisible then return end
    local ctrl = Input.GetKey(KeyCode.LeftControl) or Input.GetKey(KeyCode.RightControl)
    local shift = Input.GetKey(KeyCode.LeftShift) or Input.GetKey(KeyCode.RightShift)
    if not (ctrl and shift) then return end
    if Input.GetKeyDown(KeyCode.H) then
        st.hideHud = not st.hideHud
        st.nextCanvasScan = 0
        st.dirtyHide = true
    end
    if Input.GetKeyDown(KeyCode.C) then
        st.freeCam = not st.freeCam
        st.lastError = ""
        st.dirtyCam = true
    end
    if Input.GetKeyDown(KeyCode.P) then
        st.freezeTime = not st.freezeTime
        st.dirtyFreeze = true
    end
end

local function ensureHelper()
    if isAlive(st.go) and isAlive(st.beh) then return end
    -- Reuse an existing helper GameObject after XLuaEngine.Reload() instead of leaking duplicates.
    local go = U.GameObject.Find("AscNetCameraHelper")
    local beh = nil
    if isAlive(go) then
        beh = go:GetComponent(typeof(CS.XLuaBehaviour))
    else
        go = U.GameObject("AscNetCameraHelper")
        U.Object.DontDestroyOnLoad(go)
    end
    if not isAlive(beh) then
        beh = go:AddComponent(typeof(CS.XLuaBehaviour))
    end
    beh.LuaUpdate = function()
        pcall(checkHotkeys)
    end
    beh.LuaLateUpdate = function()
        pcall(applyHudState)
        pcall(applyFreezeState)
        pcall(stepFreeCam)
    end
    st.go = go
    st.beh = beh
end

box.sync = function(rev, hideHud, freeCam, freezeTime, resetSeq, speed, overlayVisible)
    ensureHelper()
    st.overlayVisible = overlayVisible and true or false
    if rev ~= st.appliedRev then
        st.appliedRev = rev
        st.hideHud = hideHud and true or false
        st.freeCam = freeCam and true or false
        st.freezeTime = freezeTime and true or false
        st.nextCanvasScan = 0
        st.lastError = ""
        st.dirtyHide, st.dirtyCam, st.dirtyFreeze, st.dirtySpeed = false, false, false, false
        if type(speed) == "number" and speed >= 0.5 and speed <= 100.0 then
            st.speed = speed
        end
    end
    if st.appliedReset == nil then
        st.appliedReset = resetSeq
    elseif resetSeq ~= st.appliedReset then
        st.appliedReset = resetSeq
        pcall(resetFreeCamPose)
    end
    pcall(applyHudState)
    pcall(applyFreezeState)
    -- Acquire or release the camera inside sync so the returned camera name / error is accurate on tick 1.
    if st.freeCam and not st.cam then
        pcall(acquireFreeCam)
    elseif not st.freeCam and st.cam then
        pcall(releaseFreeCam)
    end
    local dHide, dCam, dFreeze, dSpeed = st.dirtyHide, st.dirtyCam, st.dirtyFreeze, st.dirtySpeed
    st.dirtyHide, st.dirtyCam, st.dirtyFreeze, st.dirtySpeed = false, false, false, false
    local camName = (isAlive(st.cam) and st.cam.name) or ""
    local err = st.lastError or ""
    return string.format(
        "rev=%d\nd_hide=%d\nd_cam=%d\nd_freeze=%d\nd_speed=%d\nhidehud=%d\nfreecam=%d\nfreezetime=%d\nspeed=%.2f\ncam=%s\nerr=%s",
        st.appliedRev,
        dHide and 1 or 0,
        dCam and 1 or 0,
        dFreeze and 1 or 0,
        dSpeed and 1 or 0,
        st.hideHud and 1 or 0,
        st.freeCam and 1 or 0,
        st.freezeTime and 1 or 0,
        st.speed,
        camName:gsub("[\r\n]", " "),
        err:gsub("[\r\n]", " "))
end

box.teardown = function()
    if st.hideHud then
        st.hideHud = false
        pcall(applyHudState)
    end
    if st.freezeTime or st.timeFrozen then
        st.freezeTime = false
        pcall(applyFreezeState)
    end
    if st.freeCam or st.cam then
        st.freeCam = false
        pcall(releaseFreeCam)
    end
    local function detach(beh)
        if isAlive(beh) then
            beh.LuaUpdate = nil
            beh.LuaLateUpdate = nil
        end
    end
    pcall(detach, st.beh)
    local okFind, existing = pcall(U.GameObject.Find, "AscNetCameraHelper")
    if okFind and isAlive(existing) then
        pcall(function() detach(existing:GetComponent(typeof(CS.XLuaBehaviour))) end)
    end
    st.beh = nil
    st.go = nil
    box.installed = false
    pcall(collectgarbage, "collect")
end

ensureHelper()
box.installed = true
return "OK lua camera/HUD helper: installed"
