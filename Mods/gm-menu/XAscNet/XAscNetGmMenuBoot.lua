local loaded, failure = pcall(require, "XManager/XGmTestManager")
if not loaded then
    XLog.Error("AscNet GM menu failed to load: " .. tostring(failure))
end

return loaded
