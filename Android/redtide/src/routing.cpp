#include "routing.hpp"

#include <charconv>

namespace redtide {

namespace {

std::string to_lower_ascii(std::string_view s) {
    std::string out(s.size(), '\0');
    for (size_t i = 0; i < s.size(); ++i) {
        unsigned char c = static_cast<unsigned char>(s[i]);
        out[i] = static_cast<char>(c >= 'A' && c <= 'Z' ? (c - 'A' + 'a') : c);
    }
    return out;
}

std::string_view trim(std::string_view s) {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r' || s.front() == '\n')) {
        s.remove_prefix(1);
    }
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r' || s.back() == '\n')) {
        s.remove_suffix(1);
    }
    return s;
}

bool suffix_match(std::string_view host, std::string_view suffix) {
    if (host == suffix) {
        return true;
    }
    if (host.size() <= suffix.size()) {
        return false;
    }
    size_t pos = host.size() - suffix.size();
    return host[pos - 1] == '.' && host.substr(pos) == suffix;
}

constexpr std::string_view regions[] = {"en", "jp", "tw", "kr", "cn"};
constexpr std::string_view gate_path = "/api/Login/Login";

std::string_view known_region(std::string_view name) {
    for (auto region : regions) {
        if (region == name) {
            return region;
        }
    }
    return {};
}

std::string_view region_from_process(std::string_view process_name) {
    auto package = process_name.substr(0, process_name.find_first_of(std::string_view("\0:", 2)));
    if (package.starts_with("com.kurogame.")) {
        package.remove_prefix(std::string_view("com.kurogame.").size());
    } else if (package.starts_with("com.herogame.")) {
        package.remove_prefix(std::string_view("com.herogame.").size());
    } else {
        return {};
    }
    if (package.starts_with("gplay.")) {
        package.remove_prefix(std::string_view("gplay.").size());
    }
    if (package == "haru.kuro" || package == "haru.hero") {
        return "cn";
    }
    constexpr std::string_view gray_raven = "punishing.grayraven.";
    if (!package.starts_with(gray_raven) || package.substr(gray_raven.size()) == "cn") {
        return {};
    }
    return known_region(package.substr(gray_raven.size()));
}

bool has_invalid_url_character(std::string_view value) {
    for (unsigned char ch : value) {
        if (ch <= ' ' || ch == 127 || ch == '\\') {
            return true;
        }
    }
    return false;
}

std::string_view authority_host(std::string_view authority) {
    if (authority.empty() || has_invalid_url_character(authority) ||
        authority.find_first_of("@%") != std::string_view::npos) {
        return {};
    }
    auto separator = authority.find(':');
    if (authority.front() == '[') {
        auto bracket = authority.find(']');
        if (bracket == std::string_view::npos || bracket <= 1) {
            return {};
        }
        separator = bracket + 1;
        if (separator == authority.size()) {
            return authority;
        }
        if (authority[separator] != ':') {
            return {};
        }
    } else if (separator == std::string_view::npos) {
        return authority;
    }
    auto port = authority.substr(separator + 1);
    unsigned number = 0;
    const auto result = std::from_chars(port.data(), port.data() + port.size(), number);
    if (result.ec != std::errc{} || result.ptr != port.data() + port.size() ||
        number == 0 || number > 65535) {
        return {};
    }
    return authority.substr(0, separator);
}

std::string_view loopback_origin(std::string_view value) {
    auto separator = value.find("://");
    if (separator == std::string_view::npos ||
        (value.substr(0, separator) != "http" && value.substr(0, separator) != "https")) {
        return {};
    }
    while (value.size() > separator + 3 && value.ends_with('/')) {
        value.remove_suffix(1);
    }
    auto authority = value.substr(separator + 3);
    if (authority.find_first_of("/?#") != std::string_view::npos ||
        !is_loopback_host(authority_host(authority))) {
        return {};
    }
    return value;
}

bool is_gate_path(std::string_view path) {
    if (path == gate_path) {
        return true;
    }
    if (!path.starts_with(gate_path) || path.size() <= gate_path.size() + 1 ||
        path[gate_path.size()] != '-') {
        return false;
    }
    auto suffix = path.substr(gate_path.size() + 1);
    if (suffix.ends_with("-android")) {
        suffix.remove_suffix(std::string_view("-android").size());
    }
    return !known_region(suffix).empty();
}

bool is_safe_route(std::string_view path) {
    auto low = to_lower_ascii(path);
    return !low.starts_with("//") && low.find("/../") == std::string::npos &&
        low.find("/./") == std::string::npos && !low.ends_with("/..") && !low.ends_with("/.") &&
        low.find("%2e") == std::string::npos && low.find("%2f") == std::string::npos &&
        low.find("%5c") == std::string::npos && low.find("%25") == std::string::npos;
}

bool is_owned_prod_path(std::string_view path) {
    if (path.starts_with("client/notice/html/") || path.starts_with("client/notice/pic/")) {
        return true;
    }
    if (path.starts_with("client/notice/config/")) {
        auto slash = path.rfind('/');
        if (slash != std::string_view::npos) {
            auto leaf = path.substr(slash + 1);
            return leaf == "LoginNotice.json" || leaf == "GameNotice.json" ||
                   leaf == "SecondMenuNotice.json" || leaf == "PopUpPicNotice.json" ||
                   leaf == "ScrollPicNotice.json" || leaf == "ScrollTextNotice.json";
        }
    }
    return false;
}

bool is_owned_sdk_path(std::string_view path) {
    return path == "/sdkcom/v2/sys/conf.lg" || path == "/sdkcom/v2/login/accLogin.lg" ||
        path == "/sdkcom/v2/login/emailPwd.lg" || path == "/sdkcom/v2/login/auto.lg" ||
        path == "/sdkcom/v2/auth/getToken.lg";
}

}

Config parse_config(std::string_view text, std::string_view process_name) {
    Config cfg;
    cfg.region = region_from_process(process_name);
    size_t pos = 0;
    while (pos < text.size()) {
        size_t nl = text.find('\n', pos);
        std::string_view line = nl == std::string_view::npos ? text.substr(pos) : text.substr(pos, nl - pos);
        pos = nl == std::string_view::npos ? text.size() : nl + 1;
        line = trim(line);
        if (line.empty()) {
            continue;
        }
        auto eq = line.find('=');
        if (eq == std::string_view::npos) {
            continue;
        }
        auto key = trim(line.substr(0, eq));
        auto val = trim(line.substr(eq + 1));
        if (key == "origin") {
            cfg.origin = loopback_origin(val);
        } else if (key == "trace") {
            cfg.trace = (val == "1" || val == "true");
        }
    }
    return cfg;
}

bool is_loopback_host(std::string_view host) {
    auto low = to_lower_ascii(host);
    while (!low.empty() && low.back() == '.') {
        low.pop_back();
    }
    return low == "127.0.0.1" || low == "localhost" || low == "::1" || low == "[::1]";
}

std::optional<std::string> rewrite_url(const Config& cfg, std::string_view url) {
    auto origin = loopback_origin(cfg.origin);
    if (origin.empty() || known_region(cfg.region).empty() || url.empty() || has_invalid_url_character(url)) {
        return std::nullopt;
    }

    auto separator = url.find("://");
    bool absolute = separator != std::string_view::npos;
    std::string_view host;
    std::string_view suffix = url;
    if (absolute) {
        auto scheme = to_lower_ascii(url.substr(0, separator));
        if (scheme != "http" && scheme != "https") {
            return std::nullopt;
        }
        auto remainder = url.substr(separator + 3);
        auto path_start = remainder.find_first_of("/?#");
        if (path_start == std::string_view::npos || remainder[path_start] != '/') {
            return std::nullopt;
        }
        host = authority_host(remainder.substr(0, path_start));
        if (host.empty() || is_loopback_host(host)) {
            return std::nullopt;
        }
        suffix = remainder.substr(path_start);
    }
    auto end = suffix.find_first_of("?#");
    auto path = suffix.substr(0, end);
    if (!is_safe_route(path)) {
        return std::nullopt;
    }

    if (absolute) {
        auto official_host = to_lower_ascii(host);
        if (!suffix_match(official_host, "pgr-game.com") &&
            !suffix_match(official_host, "kurogame.com") &&
            !suffix_match(official_host, "kurogame.xyz") &&
            !suffix_match(official_host, "kurogame-service.com") &&
            !suffix_match(official_host, "kurogame-service.xyz") &&
            !suffix_match(official_host, "kurogame.net") &&
            !suffix_match(official_host, "kurogames.com")) return std::nullopt;
        if (is_gate_path(path)) {
            std::string redirect(origin);
            redirect.append(gate_path).append("-").append(cfg.region).append("-android");
            if (end != std::string_view::npos) {
                redirect.append(suffix.substr(end));
            }
            return redirect;
        }
        if (is_owned_sdk_path(path) ||
            (path.starts_with("/prod/") && is_owned_prod_path(path.substr(6)))) {
            return std::string(origin).append(suffix);
        }
    } else {
        if (path.starts_with('/')) {
            path.remove_prefix(1);
            suffix.remove_prefix(1);
        }
        if (is_owned_prod_path(path)) {
            return std::string(origin).append("/prod/").append(suffix);
        }
    }
    return std::nullopt;
}

}
