cmake_minimum_required(VERSION 3.22)
project(red_tide LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

if(ANDROID)
    add_library(red_tide SHARED
        src/routing.cpp
        src/arm64_reloc.cpp
        src/arm64_hook.cpp
        src/plt_hook.cpp
        src/il2cpp_hook.cpp
        src/entry.cpp
    )
    target_compile_options(red_tide PRIVATE -O2 -fvisibility=hidden -fno-exceptions -fno-rtti)
    target_link_options(red_tide PRIVATE -static-libstdc++ -Wl,-z,max-page-size=16384 -Wl,--gc-sections -Wl,--exclude-libs,ALL -Wl,--version-script=${CMAKE_CURRENT_SOURCE_DIR}/exports.map -Wl,--strip-all)
    target_link_libraries(red_tide PRIVATE log dl)

    add_library(red_tide_shield SHARED
        src/arm64_reloc.cpp
        src/arm64_hook.cpp
        src/shield.cpp
    )
    target_compile_options(red_tide_shield PRIVATE -O2 -fvisibility=hidden -fno-exceptions -fno-rtti)
    target_link_options(red_tide_shield PRIVATE -static-libstdc++ -Wl,-z,max-page-size=16384 -Wl,--gc-sections -Wl,--exclude-libs,ALL -Wl,--version-script=${CMAKE_CURRENT_SOURCE_DIR}/shield_exports.map -Wl,--strip-all)
    target_link_libraries(red_tide_shield PRIVATE log dl)
    add_custom_command(TARGET red_tide_shield POST_BUILD
        COMMAND "${CMAKE_COMMAND}" "-DNM=${CMAKE_NM}"
            "-DLIBRARY=$<TARGET_FILE:red_tide_shield>"
            "-DSHIELD_SOURCE=${CMAKE_CURRENT_SOURCE_DIR}/src/shield.cpp"
            -P "${CMAKE_CURRENT_SOURCE_DIR}/verify_shield_exports.cmake"
        VERBATIM)

    add_library(red_tide_patch SHARED
        src/redtide_patch.cpp
        src/redtide_patch_jni.cpp
    )
    target_include_directories(red_tide_patch PRIVATE src)
    target_compile_options(red_tide_patch PRIVATE -O2 -fvisibility=hidden -fno-exceptions -fno-rtti)
    target_link_options(red_tide_patch PRIVATE -static-libstdc++ -Wl,-z,max-page-size=16384 -Wl,--gc-sections -Wl,--exclude-libs,ALL -Wl,--strip-all)
    target_link_libraries(red_tide_patch PRIVATE log)

else()
    add_executable(redtide_tests
        src/routing.cpp
        src/arm64_reloc.cpp
        tests/test_routing.cpp
    )
    target_include_directories(redtide_tests PRIVATE src)

    add_executable(redtide_offline_tests
        src/redtide_patch.cpp
        tests/test_offline_patch.cpp
    )
    target_include_directories(redtide_offline_tests PRIVATE src)
endif()
