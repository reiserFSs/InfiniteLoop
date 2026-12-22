#pragma once

#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace redtide {

struct Config {
    std::string origin = "http://127.0.0.1:8080";
    std::string_view region;
    bool trace = false;
};

Config parse_config(std::string_view text, std::string_view process_name);
bool is_loopback_host(std::string_view host);
std::optional<std::string> rewrite_url(const Config& cfg, std::string_view url);

}
