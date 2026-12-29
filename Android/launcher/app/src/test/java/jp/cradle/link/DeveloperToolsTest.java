package jp.cradle.link;

import java.io.ByteArrayInputStream;
import java.io.File;
import java.io.IOException;
import java.net.ServerSocket;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.List;
import java.util.zip.ZipEntry;
import java.util.zip.ZipOutputStream;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public final class DeveloperToolsTest {
    @Rule
    public final TemporaryFolder temp = new TemporaryFolder();

    @Test
    public void probePortDetectsOpenAndClosedLoopbackSocket() throws IOException {
        int port;
        try (ServerSocket server = new ServerSocket(0)) {
            port = server.getLocalPort();
            assertTrue(DeveloperTools.probePort("127.0.0.1", port, 300));
        }
        assertFalse(DeveloperTools.probePort("127.0.0.1", port, 200));
    }

    @Test
    public void inspectApkSummarizesAssetsDexAndNativeLibs() throws IOException {
        File apk = temp.newFile("sample.apk");
        try (ZipOutputStream out = new ZipOutputStream(Files.newOutputStream(apk.toPath()))) {
            add(out, RedTideOfflinePatch.XURL_ASSET, "x");
            add(out, RedTideOfflinePatch.SDK_CONFIG, "{}");
            add(out, "classes.dex", "d1");
            add(out, "classes2.dex", "d2");
            add(out, "lib/arm64-v8a/libanort.so", "elf");
            add(out, "lib/arm64-v8a/libmain.so", "elf");
        }
        DeveloperTools.ApkInspection res = DeveloperTools.inspectApk(apk);
        assertTrue(res.hasXUrlConfig);
        assertTrue(res.hasSdkConfig);
        assertEquals(2, res.dexCount);
        assertEquals(List.of("libanort.so", "libmain.so"), res.nativeLibs);
        assertTrue(res.toSummary().contains("libanort.so"));
    }

    @Test
    public void readTailKeepsOnlyLastLines() throws IOException {
        String input = "l1\nl2\nl3\nl4\nl5\n";
        String tail = DeveloperTools.readTail(new ByteArrayInputStream(input.getBytes(StandardCharsets.UTF_8)), 3);
        assertEquals("l3\nl4\nl5", tail);
    }

    @Test
    public void termuxStartIncludesRelayDebugFlagsWhenRequested() {
        String[] plain = TermuxCommands.start(false, "start");
        assertFalse(plain[1].contains("CRADLE_RELAY_TRACE"));
        assertFalse(plain[1].contains("CRADLE_RELAY_HTTPS"));

        String[] traced = TermuxCommands.start(true, true, true, "start");
        assertTrue(traced[1].contains("INFINITE_LOOP_ONLINE=1"));
        assertTrue(traced[1].contains("CRADLE_RELAY_TRACE=1"));
        assertTrue(traced[1].contains("CRADLE_RELAY_HTTPS=1"));
    }

    private static void add(ZipOutputStream out, String name, String body) throws IOException {
        out.putNextEntry(new ZipEntry(name));
        out.write(body.getBytes(StandardCharsets.UTF_8));
        out.closeEntry();
    }
}
