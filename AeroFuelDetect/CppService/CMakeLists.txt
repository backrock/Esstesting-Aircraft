cmake_minimum_required(VERSION 3.20)
project(AeroFuelDetect LANGUAGES CXX)

if(NOT WIN32)
    message(FATAL_ERROR "AeroFuelDetect targets Windows (Win32 serial + MSVC toolchain).")
endif()

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

# The whole business engine. It is compiled twice: once into CommonLib.dll (loaded
# in-process by WPF, called through Core_*) and once into CppService.exe (headless
# commissioning harness). Keep this in sync with build.ps1 by collecting engine
# sources recursively and excluding only the harness entry points.
file(GLOB_RECURSE ENGINE_SOURCES CONFIGURE_DEPENDS
    "${CMAKE_CURRENT_SOURCE_DIR}/src/*.cpp"
)
list(FILTER ENGINE_SOURCES EXCLUDE REGEX "/src/(main|selftest)\\.cpp$")

set(SERVICE_SOURCES ${ENGINE_SOURCES} src/main.cpp src/selftest.cpp)

add_library(CommonLib SHARED ${ENGINE_SOURCES})
target_include_directories(CommonLib PRIVATE src)
target_compile_definitions(CommonLib PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX
                           _CRT_SECURE_NO_WARNINGS COMMONLIB_EXPORTS)

add_executable(CppService ${SERVICE_SOURCES})
target_include_directories(CppService PRIVATE src)
target_compile_definitions(CppService PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX
                           _CRT_SECURE_NO_WARNINGS)

if(MSVC)
    target_compile_options(CommonLib PRIVATE /W3 /utf-8)
    target_compile_options(CppService PRIVATE /W3 /utf-8)
endif()

set_target_properties(CommonLib PROPERTIES OUTPUT_NAME "CommonLib")
set_target_properties(CppService PROPERTIES OUTPUT_NAME "CppService")

# Keep all binaries in one folder so CommonLib.dll sits next to the WPF exe.
get_filename_component(OUTPUT_DIR "${CMAKE_CURRENT_SOURCE_DIR}/.." ABSOLUTE)
set_target_properties(CommonLib CppService PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY ${OUTPUT_DIR}
    LIBRARY_OUTPUT_DIRECTORY ${OUTPUT_DIR}
    ARCHIVE_OUTPUT_DIRECTORY ${OUTPUT_DIR}
)
foreach(CONFIG Debug Release RelWithDebInfo MinSizeRel)
    string(TOUPPER ${CONFIG} CONFIG_UPPER)
    set_target_properties(CommonLib CppService PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY_${CONFIG_UPPER} ${OUTPUT_DIR}
        LIBRARY_OUTPUT_DIRECTORY_${CONFIG_UPPER} ${OUTPUT_DIR}
        ARCHIVE_OUTPUT_DIRECTORY_${CONFIG_UPPER} ${OUTPUT_DIR}
    )
endforeach()

# Ship the config next to the binaries.
add_custom_command(TARGET CppService POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory ${OUTPUT_DIR}/config
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
            ${CMAKE_CURRENT_SOURCE_DIR}/config/service.json
            ${OUTPUT_DIR}/config/service.json
)
