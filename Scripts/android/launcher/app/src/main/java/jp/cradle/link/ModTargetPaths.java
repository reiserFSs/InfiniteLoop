package jp.cradle.link;

import java.util.Set;

final class ModTargetPaths {
    private static final Set<String> SUPPORTED_PACKAGES = Set.of(
        "com.kurogame.punishing.grayraven.en",
        "com.herogame.gplay.punishing.grayraven.jp",
        "com.kurogame.punishing.grayraven.tw",
        "com.kurogame.punishing.grayraven.kr",
        "com.kurogame.haru.kuro"
    );

    private ModTargetPaths() {}

    static boolean isSupportedPackage(String packageName) {
        return SUPPORTED_PACKAGES.contains(packageName);
    }

    static String resolve(String packageName, String relativePath) {
        if (!isSupportedPackage(packageName)) {
            throw new IllegalArgumentException("Unsupported game package");
        }
        if (relativePath == null || relativePath.isEmpty()
            || relativePath.startsWith("/") || relativePath.contains("\\")
            || relativePath.equals("..") || relativePath.startsWith("../")
            || relativePath.endsWith("/..") || relativePath.contains("/../")) {
            throw new IllegalArgumentException("Unsafe mod path");
        }
        return "/storage/emulated/0/Android/data/" + packageName
            + "/files/Lua/Matrix/" + relativePath;
    }
}
