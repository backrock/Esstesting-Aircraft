cmake_minimum_required(VERSION 3.20)
project(CppService LANGUAGES CXX)

if(NOT WIN32)
    message(FATAL_ERROR "CppService currently uses Windows named pipes and requires Windows.")
endif()

add_executable(CppService
    src/main.cpp
    src/core/ipc_pipe_server.cpp
    src/device/fuel_device.cpp
    src/business/detect_flow.cpp
)
target_compile_features(CppService PRIVATE cxx_std_17)
target_include_directories(CppService PRIVATE src)
target_compile_definitions(CppService PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
