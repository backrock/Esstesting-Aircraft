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
# commissioning harness). There is no IPC layer.
set(ENGINE_SOURCES
    src/core/core_engine.cpp
    src/core/core_api.cpp
    src/business/action_map.cpp
    src/business/command_router.cpp
    src/business/detect_flow.cpp
    src/device/fuel_device.cpp
    src/report/report_csv.cpp
 src/report/report_build.cpp
    src/platform/serial_port.cpp
    src/protocol/hostlink.cpp
    src/protocol/modbus_rtu.cpp
    src/storage/csv_writer.cpp
    src/util/fileio.cpp
    src/util/json_min.cpp
    src/util/logger.cpp
)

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
set(OUTPUT_DIR ${CMAKE_BINARY_DIR}/bin)
set_target_properties(CommonLib CppService PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY ${OUTPUT_DIR}
    LIBRARY_OUTPUT_DIRECTORY ${OUTPUT_DIR}
    ARCHIVE_OUTPUT_DIRECTORY ${OUTPUT_DIR}
)

# Ship the config next to the binaries.
add_custom_command(TARGET CppService POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory ${OUTPUT_DIR}/config
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
            ${CMAKE_CURRENT_SOURCE_DIR}/config/service.json
            ${OUTPUT_DIR}/config/service.json
)
