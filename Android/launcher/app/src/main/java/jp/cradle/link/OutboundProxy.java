package jp.cradle.link;

import java.net.URI;
import java.net.URISyntaxException;

final class OutboundProxy {
    private OutboundProxy() { }

    static String normalize(String value) {
        String result = parse(value);
        String text = value.trim();
        int scheme = text.indexOf("://");
        String shown = result == null ? "rejected (" + text.length() + " chars, scheme "
            + (scheme > 0 && scheme <= 10 ? text.substring(0, scheme) : "none") + ")" : result.isEmpty() ? "none" : LogDetail.address(result);
        LogDetail.changed("state", "outbound-proxy", String.valueOf(result) + "|" + shown, "outbound proxy setting: " + shown);
        return result;
    }

    private static String parse(String value) {
        String text = value.trim();
        if (text.isEmpty()) return "";
        try {
            URI uri = new URI(text).parseServerAuthority();
            String scheme = uri.getScheme();
            String path = uri.getRawPath();
            if (!("http".equals(scheme) || "socks5".equals(scheme)) || uri.getHost() == null
                || uri.getRawUserInfo() != null || uri.getRawQuery() != null || uri.getRawFragment() != null
                || !(path.isEmpty() || path.equals("/")) || uri.getPort() < 1 || uri.getPort() > 65535
                || uri.getHost().contains("%")
                || !uri.getRawAuthority().matches("(?:[A-Za-z0-9.-]+|\\[[0-9a-fA-F:.]+\\]):[0-9]{1,5}")) return null;
            String host = uri.getHost();
            if ((uri.getPort() == 18084 || uri.getPort() == 18085 || uri.getPort() == 18087)
                && (host.equalsIgnoreCase("localhost") || host.equals("127.0.0.1") || host.equals("[::1]") || host.equals("::1"))) return null;
            String result = uri.toASCIIString();
            return path.equals("/") ? result.substring(0, result.length() - 1) : result;
        } catch (URISyntaxException error) {
            return null;
        }
    }

    static String[] arguments(boolean remote, String target, String proxy) {
        LogDetail.event("state", "server start mode: " + (remote ? "remote relay to " + LogDetail.address(target) : "local server")
            + ", outbound proxy " + (proxy.isEmpty() ? "none" : LogDetail.address(proxy)));
        if (remote) return proxy.isEmpty() ? new String[] {"relay-only", target} : new String[] {"relay-only", target, proxy};
        return proxy.isEmpty() ? new String[] {"start"} : new String[] {"start", proxy};
    }
}
