cmake_minimum_required(VERSION 3.25)

# NAM's game part: an SKSE plugin that gives picked NPCs their faces when Skyrim starts.
# Its version is NAM's own, from the one place a release sets it (a new number there builds the game part again).
set(NAM_APP_PROJECT "${CMAKE_CURRENT_SOURCE_DIR}/../NpcAppearanceManager.App/NpcAppearanceManager.App.csproj")
set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${NAM_APP_PROJECT}")
file(READ "${NAM_APP_PROJECT}" NAM_APP_PROJECT_TEXT)
if(NOT NAM_APP_PROJECT_TEXT MATCHES "<Version>([0-9]+\\.[0-9]+\\.[0-9]+)</Version>")
    message(FATAL_ERROR "No <Version>x.x.x</Version> in ${NAM_APP_PROJECT}")
endif()
project(NpcAppearanceManager VERSION ${CMAKE_MATCH_1} LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 23)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# CommonLibSSE-NG 7.0.0: one build for Skyrim SE, AE and VR through Address Library.
include(FetchContent)
set(BUILD_TESTS OFF CACHE BOOL "" FORCE)
set(ENABLE_SKYRIM_SE ON CACHE BOOL "" FORCE)
set(ENABLE_SKYRIM_AE ON CACHE BOOL "" FORCE)
set(ENABLE_SKYRIM_VR ON CACHE BOOL "" FORCE)
FetchContent_Declare(
    CommonLibSSE
    GIT_REPOSITORY https://github.com/alandtse/CommonLibSSE-NG.git
    GIT_TAG 8b032fa992750d654d6d38a33731714d8b86be1f
    GIT_SUBMODULES extern/openvr
)
FetchContent_MakeAvailable(CommonLibSSE)

# DirectXTex, to read the skin textures NAM gives an NPC for the seam check (built here, without its tools and samples).
# The copy vcpkg already downloaded is used when it's there; else GitHub's.
set(BUILD_TOOLS OFF CACHE BOOL "" FORCE)
set(BUILD_SAMPLE OFF CACHE BOOL "" FORCE)
set(BUILD_DX11 OFF CACHE BOOL "" FORCE)
set(BUILD_DX12 OFF CACHE BOOL "" FORCE)
set(BC_USE_OPENMP OFF CACHE BOOL "" FORCE)
set(ENABLE_SPECTRE_MITIGATION OFF CACHE BOOL "" FORCE)
file(TO_CMAKE_PATH "$ENV{LOCALAPPDATA}/vcpkg/downloads/Microsoft-DirectXTex-may2026.tar.gz" NAM_DIRECTXTEX_LOCAL)
if(NOT EXISTS "${NAM_DIRECTXTEX_LOCAL}")
    set(NAM_DIRECTXTEX_LOCAL https://github.com/microsoft/DirectXTex/archive/refs/tags/may2026.tar.gz)
endif()
FetchContent_Declare(
    DirectXTex
    URL "${NAM_DIRECTXTEX_LOCAL}"
    URL_HASH SHA256=204ae68a66fb15d87867d836efbac9ae5aa799ca2a1867024d96a8168fa3651f
    DOWNLOAD_EXTRACT_TIMESTAMP ON
)
FetchContent_MakeAvailable(DirectXTex)

find_package(tomlplusplus CONFIG REQUIRED)
find_package(lz4 CONFIG REQUIRED)
find_package(ZLIB REQUIRED)
find_path(DETOURS_INCLUDE_DIRS "detours/detours.h" REQUIRED)
find_library(DETOURS_LIBRARY detours REQUIRED)

add_library(${PROJECT_NAME} SHARED
    src/main.cpp
    src/PCH.h
    src/Files/Archive.cpp
    src/Files/Archive.h
    src/Files/MeshNames.cpp
    src/Files/MeshNames.h
    src/Files/Redirect.cpp
    src/Files/Redirect.h
    src/Files/PatchFiles.cpp
    src/Files/PatchFiles.h
    src/Files/Trim.cpp
    src/Files/Trim.h
    src/Log/Checks.cpp
    src/Log/Checks.h
    src/Log/Crash.cpp
    src/Log/Crash.h
    src/Log/CrashCatch.cpp
    src/Log/CrashCatch.h
    src/Log/CrashCause.h
    src/Log/Hooks.cpp
    src/Log/Hooks.h
    src/Log/FileSink.cpp
    src/Log/FaceParts.h
    src/Log/MeshFile.h
    src/Log/Record.cpp
    src/Log/Record.h
    src/Log/Trail.cpp
    src/Log/Watch.cpp
    src/Log/Watch.h
    src/Log/Trail.h
    src/Picks/Forms.cpp
    src/Picks/Forms.h
    src/Picks/KidBodies.cpp
    src/Picks/KidBodies.h
    src/Picks/List.cpp
    src/Picks/List.h
    src/Picks/Looks.cpp
    src/Picks/Looks.h
    src/Picks/Picks.cpp
    src/Picks/Picks.h
    src/Picks/Skeletons.cpp
    src/Picks/Skeletons.h
    src/Picks/SkinEdges.h
    src/Picks/Voices.cpp
    src/Picks/Voices.h
)

target_include_directories(${PROJECT_NAME} PRIVATE src ${DETOURS_INCLUDE_DIRS})
target_precompile_headers(${PROJECT_NAME} PRIVATE src/PCH.h)
target_link_libraries(${PROJECT_NAME} PRIVATE
    CommonLibSSE::CommonLibSSE
    DirectXTex
    tomlplusplus::tomlplusplus
    lz4::lz4
    ZLIB::ZLIB
    ${DETOURS_LIBRARY}
)
target_compile_definitions(${PROJECT_NAME} PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX
    NAM_VERSION_MAJOR=${PROJECT_VERSION_MAJOR} NAM_VERSION_MINOR=${PROJECT_VERSION_MINOR} NAM_VERSION_PATCH=${PROJECT_VERSION_PATCH})
target_compile_options(${PROJECT_NAME} PRIVATE /W4 /permissive- /Zc:preprocessor /utf-8 /EHsc /MP)

# NAM ships the built game part from lib\Game.
add_custom_command(TARGET ${PROJECT_NAME} POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:${PROJECT_NAME}>"
        "${CMAKE_CURRENT_SOURCE_DIR}/../../lib/Game/$<TARGET_FILE_NAME:${PROJECT_NAME}>"
)

# Development only: also copies it to the folder in NAM_DEV_DLL_FOLDER, if that's set (see CopyToDev.cmake).
add_custom_command(TARGET ${PROJECT_NAME} POST_BUILD
    COMMAND ${CMAKE_COMMAND} "-DDLL=$<TARGET_FILE:${PROJECT_NAME}>" -P "${CMAKE_CURRENT_SOURCE_DIR}/CopyToDev.cmake"
)
