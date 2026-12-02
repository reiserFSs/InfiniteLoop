package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

import org.junit.Test;

public final class ModTargetPathsTest {
    @Test
    public void resolvesSupportedRegionUnderLuaMatrix() {
        assertEquals(
            "/storage/emulated/0/Android/data/com.herogame.gplay.punishing.grayraven.jp/files/Lua/Matrix/XAscNet/Probe.lua",
            ModTargetPaths.resolve(
                "com.herogame.gplay.punishing.grayraven.jp",
                "XAscNet/Probe.lua"
            )
        );
    }

    @Test
    public void supportsEveryConfiguredRegion() {
        for (String packageName : new String[] {
            "com.kurogame.punishing.grayraven.en",
            "com.herogame.gplay.punishing.grayraven.jp",
            "com.kurogame.punishing.grayraven.tw",
            "com.kurogame.punishing.grayraven.kr",
            "com.kurogame.haru.kuro"
        }) {
            assertEquals(true, ModTargetPaths.isSupportedPackage(packageName));
        }
    }

    @Test
    public void rejectsUnknownPackagesAndUnsafePaths() {
        assertThrows(IllegalArgumentException.class,
            () -> ModTargetPaths.resolve("example.invalid", "XAscNet/Probe.lua"));
        assertThrows(IllegalArgumentException.class,
            () -> ModTargetPaths.resolve("com.herogame.gplay.punishing.grayraven.jp", "../Probe.lua"));
        assertThrows(IllegalArgumentException.class,
            () -> ModTargetPaths.resolve("com.herogame.gplay.punishing.grayraven.jp", "/Probe.lua"));
        assertThrows(IllegalArgumentException.class,
            () -> ModTargetPaths.resolve("com.herogame.gplay.punishing.grayraven.jp", "XAscNet\\Probe.lua"));
    }
}
