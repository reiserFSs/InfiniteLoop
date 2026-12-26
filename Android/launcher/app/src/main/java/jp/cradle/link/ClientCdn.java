package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.File;
import java.net.HttpURLConnection;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.LinkedHashMap;
import java.util.Arrays;
import java.util.zip.ZipFile;
import java.util.zip.ZipEntry;
import java.util.LinkedHashSet;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

final class ClientCdn {
    private static final int TEXT_LIMIT = 256 * 1024;
    private static final int INDEX_LIMIT = 32 * 1024 * 1024;
    private static final Pattern APP_VERSION = Pattern.compile("^([0-9]{1,3}\\.[0-9]{1,3}\\.[0-9]{1,3})(?:\\.[0-9]+)?$");
    private static final Pattern LAUNCH_VERSION = Pattern.compile("\"LeastLaunchVersion\"\\s*:\\s*\"?([0-9]{1,10})");

    private static final class Region {
        final String host;
        final String identifier;
        final String key;
        final String channel;
        final String playPackage;
        final String apkHost;

        Region(String host, String identifier, String key, String channel, String playPackage, String apkHost) {
            this.host = host;
            this.identifier = identifier;
            this.key = key;
            this.channel = channel;
            this.playPackage = playPackage;
            this.apkHost = apkHost;
        }

        String origin() {
            return "https://" + host + "/prod/";
        }
    }

    private static final Map<String, Region> REGIONS = Map.of(
        "EN", new Region("prod-encdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.en",
            "clEoudH0zUSDQsQa", "1819", "com.kurogame.gplay.punishing.grayraven.en", ""),
        "JP", new Region("prod-jpcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.jp",
            "u6ubWH4wy50y8LDz", "1806", "com.herogame.gplay.punishing.grayraven.jp", ""),
        // "CN", new Region("prod-zspnsalicdn.kurogame.com", "com.kurogame.haru.kuro",
        //     "tAWC541FSRl5WHwq", "18", "", "zspms-txcdn-media.kurogame.com"),
        "KR", new Region("prod-krcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.kr",
            "vxUrzyBXEyY1L5T8", "1815", "com.herogame.gplay.punishing.grayraven.kr", ""),
        "TW", new Region("prod-twcdn-ak.pgr-game.com", "com.kurogame.punishing.grayraven.tw",
            "KaWGXt8A8wm5iqm5", "1776", "com.herogame.gplay.punishing.grayraven.tw",
            "media-cdn-zspms.kurogame.net"));

    private static final Map<String, String> MIRRORS = Map.of(
        "prod-encdn-ak.pgr-game.com", "prod-encdn-aliyun.kurogame.net",
        "prod-jpcdn-ak.pgr-game.com", "prod-jpcdn-aliyun.kurogame.net",
        "prod-zspns-txcdn.kurogame.com", "prod-zspnsalicdn.kurogame.com",
        "prod-krcdn-ak.pgr-game.com", "prod-krcdn-aliyun.kurogame.net",
        "prod-twcdn-ak.pgr-game.com", "prod-twcdn-aliyun.kurogame.net");

    // APK-derived XBuildConfig is preferred; these are compatibility hints, not a version pin.
    // The 7.0 hints from supported-client.json are tried only against official Android metadata.
    private static final Map<String, String> KEY_70 = Map.of(
        "EN", "O7flkAzXnuVnBmYk", "JP", "PmbFdeo7JRE4Z47K",
        "KR", "52z50zHrAOOW8xqo", "TW", "03uQL9cxI4DIJHTn");
    private static final int APK_CONFIG_LIMIT = 128 * 1024 * 1024;
    private static final Pattern APK_KEY = Pattern.compile(
        "\\x07\\x00\\x00\\x00Release\\x00{0,3}\\x10\\x00\\x00\\x00([A-Za-z0-9_-]{16})");

    static Set<String> configKeys(byte[] data, String canonical, String installedPackage, String versionName) {
        Set<String> keys = new LinkedHashSet<>();
        String text = new String(data, StandardCharsets.ISO_8859_1);
        for (int pos = text.indexOf("XBuildConfig"); pos >= 0; pos = text.indexOf("XBuildConfig", pos + 12)) {
            int next = text.indexOf("XBuildConfig", pos + 12);
            int end = Math.min(text.length(), pos + 4096);
            if (next >= 0) end = Math.min(end, next);
            String block = text.substring(pos, end);
            if (!block.contains(canonical) && !block.contains(installedPackage)) continue;
            if (configVersions(versionName).stream().noneMatch(block::contains)) continue;
            Matcher matcher = APK_KEY.matcher(block);
            while (matcher.find()) {
                keys.add(matcher.group(1));
                if (keys.size() >= 4) return keys;
            }
        }
        return keys;
    }

    static Set<String> apkConfigKeys(String code, String version, String installedPackage, String[] paths) {
        Region region = REGIONS.get(code);
        Set<String> keys = new LinkedHashSet<>();
        if (region == null || paths == null || installedPackage == null) return keys;
        for (String path : paths) {
            if (path == null) continue;
            try (ZipFile apk = new ZipFile(new File(path))) {
                java.util.Enumeration<? extends ZipEntry> entries = apk.entries();
                while (entries.hasMoreElements()) {
                    ZipEntry entry = entries.nextElement();
                    String base = entry.getName().substring(entry.getName().lastIndexOf('/') + 1);
                    if (!(base.equals("resources.assets") || base.equals("globalgamemanagers.assets") || base.equals("data.unity3d"))
                        || entry.getSize() <= 0) continue;
                    try (InputStream input = apk.getInputStream(entry)) {
                        byte[] buffer = new byte[1024 * 1024 + 4112];
                        int tail = 0, remaining = APK_CONFIG_LIMIT;
                        for (int n; remaining > 0 && (n = input.read(buffer, tail, Math.min(1024 * 1024, remaining))) > 0;) {
                            remaining -= n;
                            int length = tail + n;
                            keys.addAll(configKeys(Arrays.copyOf(buffer, length), region.identifier, installedPackage, version));
                            if (keys.size() >= 4) return keys;
                            tail = Math.min(4112, length);
                            System.arraycopy(buffer, length - tail, buffer, 0, tail);
                        }
                    }
                }
            } catch (IOException | RuntimeException unavailable) {
                LogDetail.event("net", "client CDN " + code + ": installed APK configuration unavailable");
            }
        }
        return keys;
    }

    private static Set<String> configRoutes(String code, String installedVersion, String installedPackage,
                                            Set<String> discovered) {
        Region region = REGIONS.get(code);
        Set<String> keys = new LinkedHashSet<>(discovered);
        String hint = KEY_70.get(code);
        if (installedVersion != null && installedVersion.startsWith("7.") && hint != null) keys.add(hint);
        keys.add(region.key);
        if (hint != null) keys.add(hint);
        Set<String> identifiers = new LinkedHashSet<>();
        identifiers.add(region.identifier);
        if (installedPackage != null && code.equals(ClientPackages.region(installedPackage))) identifiers.add(installedPackage);
        Set<String> routes = new LinkedHashSet<>();
        for (String key : keys) {
            if (!key.matches("[A-Za-z0-9_-]{16}")) continue;
            for (String identifier : identifiers) {
                for (String version : configVersions(installedVersion)) routes.add(key + "/" + identifier + "/" + version + "/android/");
            }
        }
        return routes;
    }

    @FunctionalInterface
    interface Fetcher {
        byte[] read(String url, int limit) throws IOException;
    }

    static final class Result {
        final String applicationVersion;
        final String configKey;
        final String liveBuild;
        final String preloadBuild;
        final String matrixHash;
        final String launchBuild;
        final URI androidSource;

        Result(String applicationVersion, String configKey, String liveBuild, String preloadBuild, String matrixHash, String launchBuild, URI androidSource) {
            this.applicationVersion = applicationVersion;
            this.configKey = configKey;
            this.liveBuild = liveBuild;
            this.preloadBuild = preloadBuild;
            this.matrixHash = matrixHash;
            this.launchBuild = launchBuild;
            this.androidSource = androidSource;
        }
    }

    private ClientCdn() {}

    static URI fetchDownloadPage(String code, String cached) {
        return fetchDownloadPage(code, cached, ClientCdn::readWithMirror);
    }

    static URI fetchDownloadPage(String code, String cached, Fetcher fetcher) {
        Region region = REGIONS.get(code);
        if (region == null) throw new IllegalArgumentException("Unsupported client region");
        byte[] catalog = optional(fetcher, region.origin() + "client/patch/config.js", TEXT_LIMIT);
        LogDetail.event("net", "client CDN " + code + ": download page from " + (catalog == null
            ? "the cached address (store catalog unavailable, cached " + (cached == null ? "none" : LogDetail.url(cached)) + ")"
            : "the store catalog (" + catalog.length + " bytes)"));
        return catalog == null ? validatedDownload(region, cached) : androidSource(region, catalog);
    }

    static Result fetchMetadata(String region, String installedVersion) throws IOException {
        return fetchMetadata(region, installedVersion, ClientCdn::readWithMirror);
    }

    static Result fetchMetadata(String code, String installedVersion, Fetcher fetcher) throws IOException {
        return fetch(code, installedVersion, fetcher, false, null, Set.of());
    }

    static Result fetch(String code, String installedVersion, Fetcher fetcher) throws IOException {
        return fetch(code, installedVersion, fetcher, true, null, Set.of());
    }

    static Result fetchMetadata(String code, String installedVersion, String installedPackage, String[] apkPaths) throws IOException {
        return fetch(code, installedVersion, ClientCdn::readWithMirror, false, installedPackage,
                     apkConfigKeys(code, installedVersion, installedPackage, apkPaths));
    }

    static Result fetchMetadata(String code, String installedVersion, String installedPackage, Set<String> keys,
                                Fetcher fetcher) throws IOException {
        return fetch(code, installedVersion, fetcher, false, installedPackage, keys);
    }

    private static Result fetch(String code, String installedVersion, Fetcher fetcher, boolean verifyIndexes,
                                String installedPackage, Set<String> keys) throws IOException {
        Region region = REGIONS.get(code);
        if (region == null) {
            LogDetail.event("net", "client CDN: unsupported region " + code);
            throw new IOException("Unsupported client region");
        }
        long started = LogDetail.now();
        LogDetail.event("net", "client CDN " + code + ": " + (verifyIndexes ? "full check" : "metadata") + " for installed version "
            + installedVersion + ", config versions to try " + configVersions(installedVersion));
        byte[] config = null;
        String route = null;
        String appVersion = null;
        String configKey = null;
        for (String candidate : configRoutes(code, installedVersion, installedPackage, keys)) {
            String version = candidate.split("/")[2];
            try {
                byte[] body = fetcher.read(region.origin() + "client/config/" + candidate + "config.tab", TEXT_LIMIT);
                Map<String, String> offered = rows(body);
                String offeredLive = build(offered.get("LeastVersionFile"));
                String offeredTarget = build(offered.get("PreloadSvnVersion"));
                boolean offeredPreload = offeredLive != null && offeredTarget != null
                    && "1".equals(offered.get("PreloadEnable")) && Long.parseLong(offeredTarget) > Long.parseLong(offeredLive);
                String offeredSha = offered.get(offeredPreload ? "PreloadSha" : "IndexSha1");
                if (offeredLive == null || offeredSha == null || !offeredSha.matches("(?i)[a-f0-9]{40}")) {
                    LogDetail.event("net", "client CDN " + code + ": config " + version + " (" + body.length + " bytes, "
                        + rows(body).size() + " rows) has no valid LeastVersionFile");
                    continue;
                }
                config = body;
                appVersion = version;
                configKey = candidate.split("/")[0];
                route = region.origin() + "client/patch/" + candidate + "Release/";
                break;
            } catch (IOException ignored) {
                LogDetail.event("net", "client CDN " + code + ": config " + version + " unavailable: " + LogDetail.brief(ignored));
            }
        }
        if (config == null) {
            LogDetail.event("net", "client CDN " + code + ": no official Android configuration after " + (LogDetail.now() - started) + " ms");
            throw new IOException("Official Android configuration could not be read");
        }

        Map<String, String> fields = rows(config);
        String live = build(fields.get("LeastVersionFile"));
        String target = build(fields.get("PreloadSvnVersion"));
        boolean preloading = "1".equals(fields.get("PreloadEnable")) && target != null
            && Long.parseLong(target) > Long.parseLong(live);
        String matrixBuild = preloading ? target : live;
        String sha = fields.get(preloading ? "PreloadSha" : "IndexSha1");
        if (sha == null || !sha.matches("(?i)[a-f0-9]{40}")) throw new IOException("Matrix SHA-1 missing");
        sha = sha.toLowerCase(Locale.ROOT);
        int size = preloading ? positiveSize(fields.get("PreloadSize")) : INDEX_LIMIT;
        LogDetail.event("net", "client CDN " + code + ": config " + appVersion + " live build " + live + ", preload build " + target
            + " (enabled " + fields.get("PreloadEnable") + ") -> " + (preloading ? "preloading " + target : "live " + live)
            + ", matrix sha1 " + LogDetail.prefix(sha) + ", index limit " + LogDetail.bytes(size));
        if (verifyIndexes) {
            byte[] matrix = fetcher.read(route + matrixBuild + "/matrix/index", size);
            String actual = sha1(matrix);
            boolean good = sha.equals(actual) && !(preloading && size != matrix.length);
            LogDetail.event("net", "client CDN " + code + ": matrix index " + LogDetail.bytes(matrix.length)
                + (preloading ? " (expected " + size + ")" : "") + ", sha1 expected " + LogDetail.prefix(sha) + ", actual "
                + LogDetail.prefix(actual) + " -> " + (good ? "verified" : "FAILED"));
            if (!sha.equals(actual) || (preloading && size != matrix.length)) {
                throw new IOException("Matrix index failed official integrity verification");
            }
        }

        byte[] store = optional(fetcher, region.origin() + "client/patch/config.js", TEXT_LIMIT);

        String launchBuild = build(fields.get("LeastLaunchVersion"));
        if (preloading) {
            byte[] prerelease = optional(fetcher, route + target + "/LastBuildVersion.json", TEXT_LIMIT);
            if (prerelease != null) {
                Matcher launch = LAUNCH_VERSION.matcher(new String(prerelease, StandardCharsets.UTF_8));
                if (launch.find()) launchBuild = build(launch.group(1));
            }
        }
        if (launchBuild == null) {
            byte[] updates = optional(fetcher, route + "LastBuildVersion.json", TEXT_LIMIT);
            if (updates != null) {
                Matcher launch = LAUNCH_VERSION.matcher(new String(updates, StandardCharsets.UTF_8));
                if (launch.find()) launchBuild = build(launch.group(1));
            }
        }
        String launchSource = launchBuild == null ? "none" : "config or LastBuildVersion.json";
        if (launchBuild != null && verifyIndexes) {
            byte[] launch = optional(fetcher, route + launchBuild + "/launch/index", TEXT_LIMIT);
            if (launch == null || !new String(launch, StandardCharsets.US_ASCII).startsWith("UnityFS\0")) {
                LogDetail.event("net", "client CDN " + code + ": launch index of build " + launchBuild + " is "
                    + (launch == null ? "unavailable" : "not a UnityFS bundle (" + launch.length + " bytes)") + "; launch build dropped");
                launchBuild = null;
            }
        }

        URI source = androidSource(region, store);
        LogDetail.event("net", "client CDN " + code + ": done in " + (LogDetail.now() - started) + " ms; app version " + appVersion
            + ", launch build " + launchBuild + " (" + launchSource + "), store catalog " + (store == null ? "unavailable" : store.length + " bytes")
            + ", Android source " + LogDetail.url(source.toString()));
        return new Result(appVersion, configKey, live, preloading ? target : null, sha, launchBuild, source);
    }

    private static Set<String> configVersions(String installedVersion) {
        if (installedVersion == null) return Set.of("4.9.0");
        Matcher match = APP_VERSION.matcher(installedVersion);
        if (!match.matches()) return Set.of();
        String version = match.group(1);
        Set<String> candidates = new LinkedHashSet<>();
        candidates.add(version);
        candidates.add(version.substring(0, version.lastIndexOf('.') + 1) + "0");
        return candidates;
    }

    private static Map<String, String> rows(byte[] body) {
        Map<String, String> out = new LinkedHashMap<>();
        for (String line : new String(body, StandardCharsets.UTF_8).split("\\r?\\n")) {
            String[] cols = line.split("\\t", -1);
            if (cols.length >= 3) out.put(cols[0], cols[2].trim());
        }
        return out;
    }

    private static String build(String value) {
        return value != null && value.matches("[0-9]{1,10}") ? value : null;
    }

    private static int positiveSize(String value) throws IOException {
        try {
            int size = Integer.parseInt(value);
            if (size > 0 && size <= INDEX_LIMIT) return size;
        } catch (NumberFormatException ignored) {
        }
        throw new IOException("Invalid official preload index size");
    }

    private static URI androidSource(Region region, byte[] catalog) {
        if (catalog != null) {
            String text = new String(catalog, StandardCharsets.UTF_8);
            Matcher entry = Pattern.compile("\"A?" + region.channel + "\"\\s*:\\s*\"(https?://[^\"\\s]+)\"").matcher(text);
            if (entry.find()) {
                return validatedDownload(region, entry.group(1));
            }
            LogDetail.event("net", "client CDN: store catalog has no entry for channel " + region.channel);
        }
        return validatedDownload(region, null);
    }

    private static URI validatedDownload(Region region, String offeredUrl) {
        if (offeredUrl != null) {
            try {
                URI offered = URI.create(offeredUrl.replaceFirst("^http:", "https:"));
                if ("https".equals(offered.getScheme()) && offered.getUserInfo() == null && offered.getPort() == -1) {
                    if (!region.apkHost.isEmpty() && region.apkHost.equals(offered.getHost())
                            && offered.getPath().toLowerCase(Locale.ROOT).endsWith(".apk")) return offered;
                    if ("play.google.com".equals(offered.getHost())
                            && "/store/apps/details".equals(offered.getPath())
                            && offered.getRawQuery() != null
                            && Set.of(offered.getRawQuery().split("&")).contains("id=" + region.playPackage)) return offered;
                }
                LogDetail.event("net", "client CDN: offered download " + LogDetail.url(offeredUrl) + " is not an accepted APK or store page; using the default");
            } catch (IllegalArgumentException ignored) {
                LogDetail.event("net", "client CDN: offered download address is malformed (" + offeredUrl.length() + " chars); using the default");
            }
        }
        if (region.playPackage.isEmpty()) return URI.create("https://pns.kurogame.com/");
        return URI.create("https://play.google.com/store/apps/details?id=" + region.playPackage);
    }

    private static byte[] optional(Fetcher fetcher, String url, int limit) {
        try {
            return fetcher.read(url, limit);
        } catch (IOException ignored) {
            return null;
        }
    }

    private static byte[] readWithMirror(String url, int limit) throws IOException {
        try {
            return read(url, limit);
        } catch (IOException primary) {
            URI source = URI.create(url);
            String mirror = MIRRORS.get(source.getHost());
            if (mirror == null) throw primary;
            LogDetail.event("net", "client CDN: " + source.getHost() + " failed (" + primary.getClass().getSimpleName() + "), trying mirror " + mirror);
            try {
                return read("https://" + mirror + source.getRawPath(), limit);
            } catch (IOException alternate) {
                alternate.addSuppressed(primary);
                throw alternate;
            }
        }
    }

    private static byte[] read(String url, int limit) throws IOException {
        HttpURLConnection connection = (HttpURLConnection) URI.create(url).toURL().openConnection();
        connection.setInstanceFollowRedirects(false);
        connection.setConnectTimeout(5000);
        connection.setReadTimeout(12000);
        long started = LogDetail.now();
        String request = "GET " + LogDetail.url(url);
        int status = -1;
        long received = 0;
        boolean logged = false;
        try {
            status = connection.getResponseCode();
            String headers = "type " + connection.getHeaderField("Content-Type") + ", length " + connection.getHeaderField("Content-Length")
                + ", etag " + (connection.getHeaderField("ETag") == null ? "no" : "yes")
                + ", last-modified " + (connection.getHeaderField("Last-Modified") == null ? "no" : "yes");
            if (status != 200) {
                String location = connection.getHeaderField("Location");
                LogDetail.event("net", request + " -> HTTP " + status + " in " + (LogDetail.now() - started) + " ms; " + headers
                    + (location == null ? "" : ", redirect to " + LogDetail.url(location) + " (not followed)"));
                logged = true;
                throw new IOException("CDN HTTP " + status);
            }
            if (connection.getContentLengthLong() > limit) {
                LogDetail.event("net", request + " -> 200 but " + headers + " exceeds the limit " + LogDetail.bytes(limit));
                logged = true;
                throw new IOException("CDN response too large");
            }
            try (InputStream in = connection.getInputStream(); ByteArrayOutputStream result = new ByteArrayOutputStream()) {
                byte[] block = new byte[16384];
                for (int count; (count = in.read(block)) != -1;) {
                    if (count > limit - result.size()) throw new IOException("CDN response too large");
                    result.write(block, 0, count);
                    received += count;
                }
                long elapsed = LogDetail.now() - started;
                LogDetail.event("net", request + " -> 200, " + LogDetail.bytes(result.size()) + " in " + elapsed + " ms ("
                    + LogDetail.rate(result.size(), elapsed) + "); " + headers);
                return result.toByteArray();
            }
        } catch (IOException | RuntimeException failure) {
            if (!logged) {
                LogDetail.event("net", request + (status == -1 ? " -> no response" : " -> 200, body failed after " + LogDetail.bytes(received))
                    + " after " + (LogDetail.now() - started) + " ms (connect timeout 5000 ms, read timeout 12000 ms): " + LogDetail.brief(failure));
            }
            throw failure;
        } finally {
            connection.disconnect();
        }
    }

    private static String sha1(byte[] bytes) throws IOException {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-1").digest(bytes);
            StringBuilder text = new StringBuilder(digest.length * 2);
            for (byte value : digest) {
                text.append(Character.forDigit((value >>> 4) & 15, 16));
                text.append(Character.forDigit(value & 15, 16));
            }
            return text.toString();
        } catch (NoSuchAlgorithmException error) {
            throw new IOException(error);
        }
    }

}
