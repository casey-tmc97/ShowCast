cmake_minimum_required(VERSION 3.21)
project(ShowCastAjaAdapter LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")   # static CRT: no VC++ redist needed

# libajantv2 version. Must be compatible with the AJA driver installed on the playout machine —
# KONA 3G is end-of-life, so if the newest driver that supports it is older than this SDK,
# set this to the matching tag (e.g. -DAJA_NTV2_TAG=ntv2_17_6_0).
set(AJA_NTV2_TAG "ntv2_18_0_0" CACHE STRING "libajantv2 git tag")
# Point at an existing checkout instead of downloading (optional).
set(AJA_NTV2_SOURCE_DIR "" CACHE PATH "Existing libajantv2 source tree")

set(AJANTV2_BUILD_OPENSOURCE ON  CACHE BOOL "" FORCE)
set(AJANTV2_BUILD_SHARED     OFF CACHE BOOL "" FORCE)
set(AJANTV2_DISABLE_DEMOS    ON  CACHE BOOL "" FORCE)
set(AJANTV2_DISABLE_DRIVER   ON  CACHE BOOL "" FORCE)
set(AJANTV2_DISABLE_TESTS    ON  CACHE BOOL "" FORCE)
set(AJANTV2_DISABLE_TOOLS    ON  CACHE BOOL "" FORCE)
set(AJANTV2_DISABLE_PLUGIN_LOAD ON CACHE BOOL "" FORCE)

if(AJA_NTV2_SOURCE_DIR)
    add_subdirectory(${AJA_NTV2_SOURCE_DIR} libajantv2 EXCLUDE_FROM_ALL)
else()
    include(FetchContent)
    FetchContent_Declare(libajantv2
        GIT_REPOSITORY https://github.com/aja-video/libajantv2.git
        GIT_TAG        ${AJA_NTV2_TAG}
        GIT_SHALLOW    TRUE)
    FetchContent_GetProperties(libajantv2)
    if(NOT libajantv2_POPULATED)
        FetchContent_Populate(libajantv2)
        add_subdirectory(${libajantv2_SOURCE_DIR} ${libajantv2_BINARY_DIR} EXCLUDE_FROM_ALL)
    endif()
endif()

add_library(ShowCastAjaAdapter SHARED ShowCastAjaAdapter.cpp)
target_link_libraries(ShowCastAjaAdapter PRIVATE ajantv2)
