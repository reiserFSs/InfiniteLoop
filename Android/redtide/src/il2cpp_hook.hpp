#pragma once

#include "routing.hpp"

namespace redtide {

void set_il2cpp_config(const Config& cfg);
void* intercept_il2cpp_dlsym(void* handle, const char* symbol, void* real_ptr);

}
