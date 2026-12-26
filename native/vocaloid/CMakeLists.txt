cmake_minimum_required(VERSION 3.22)
project(VocaloidCleanRoom LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)

function(add_vocaloid_lib target_name family_num)
    add_library(${target_name} SHARED vocaloid_engine.cpp)
    target_compile_definitions(${target_name} PRIVATE VOCALOID_FAMILY=${family_num})
    set_target_properties(${target_name} PROPERTIES
        OUTPUT_NAME ${target_name}
        CXX_VISIBILITY_PRESET hidden
        VISIBILITY_INLINES_HIDDEN YES)
    if(ANDROID)
        target_link_options(${target_name} PRIVATE "LINKER:-z,max-page-size=16384")
    endif()
    if(NOT MSVC)
        target_compile_options(${target_name} PRIVATE -O2 -Wall -Wextra)
        target_link_libraries(${target_name} PRIVATE m)
    endif()
endfunction()

add_vocaloid_lib(vocaloid4 4)
add_vocaloid_lib(vocaloid6 6)
add_vocaloid_lib(vocaloid7 7)

include(CTest)
if(BUILD_TESTING)
    foreach(family IN ITEMS 4 6 7)
        add_executable(vocaloid${family}_render_test render_score_test.cpp)
        target_compile_definitions(vocaloid${family}_render_test PRIVATE VOCALOID_FAMILY=${family})
        target_link_libraries(vocaloid${family}_render_test PRIVATE vocaloid${family})
        add_test(NAME vocaloid${family}_render_score COMMAND vocaloid${family}_render_test "${CMAKE_CURRENT_BINARY_DIR}")
    endforeach()
endif()
