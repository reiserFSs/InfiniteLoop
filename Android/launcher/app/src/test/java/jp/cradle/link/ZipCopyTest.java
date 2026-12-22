package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertThrows;
import static org.junit.Assert.assertTrue;

import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.util.List;
import java.util.Random;
import java.util.zip.CRC32;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;

import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public final class ZipCopyTest {
    @Rule public final TemporaryFolder files = new TemporaryFolder();

    @Test
    public void copiesEntriesAsTheyAreAndSwapsOnlyWhatIsAsked() throws Exception {
        byte[] big = new byte[300_000];
        new Random(7).nextBytes(big);
        for (int i = 0; i < big.length; i += 3) big[i] = 0;
        File source = files.newFile("in.apk");
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(source.toPath()))) {
            deflated(zip, "AndroidManifest.xml", new byte[] {1, 2, 3});
            deflated(zip, "assets/data.bin", big);
            stored(zip, "res/raw/a.wav", new byte[] {4, 5});
            deflated(zip, "res/raw/b.wav", big);
            deflated(zip, "lib/arm64-v8a/libmain.so", new byte[] {6, 6, 6, 6, 6, 6, 6, 6});
            zip.putNextEntry(new ZipEntry("assets/dir/"));
            zip.closeEntry();
        }
        File target = files.newFile("out.apk");
        boolean done = ZipCopy.rewrite(source, target, name -> switch (name) {
            case "AndroidManifest.xml" -> List.of(new ZipCopy.Out(name, new byte[] {9, 9}, false));
            case "lib/arm64-v8a/libmain.so" -> List.of(new ZipCopy.Out("lib/arm64-v8a/libmain_orig.so", null, true),
                new ZipCopy.Out(name, new byte[] {7}, true));
            default -> List.of(new ZipCopy.Out(name, null, name.startsWith("res/raw/")));
        });
        assertTrue(done);
        try (ZipFile zip = new ZipFile(target)) {
            assertEquals(7, zip.size());
            assertArrayEquals(new byte[] {9, 9}, read(zip, "AndroidManifest.xml"));
            assertEquals(ZipEntry.DEFLATED, zip.getEntry("AndroidManifest.xml").getMethod());
            assertArrayEquals(big, read(zip, "assets/data.bin"));
            assertEquals(ZipEntry.DEFLATED, zip.getEntry("assets/data.bin").getMethod());
            assertArrayEquals(new byte[] {4, 5}, read(zip, "res/raw/a.wav"));
            assertArrayEquals(big, read(zip, "res/raw/b.wav"));
            assertEquals(ZipEntry.STORED, zip.getEntry("res/raw/b.wav").getMethod());
            assertArrayEquals(new byte[] {6, 6, 6, 6, 6, 6, 6, 6}, read(zip, "lib/arm64-v8a/libmain_orig.so"));
            assertEquals(ZipEntry.STORED, zip.getEntry("lib/arm64-v8a/libmain_orig.so").getMethod());
            assertArrayEquals(new byte[] {7}, read(zip, "lib/arm64-v8a/libmain.so"));
            assertTrue(zip.getEntry("assets/dir/").isDirectory());
        }
    }

    @Test
    public void refusesDuplicateNamesAndLeavesZip64ToTheSlowPath() throws Exception {
        File source = files.newFile("small.apk");
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(source.toPath()))) {
            deflated(zip, "a", new byte[] {1});
            deflated(zip, "b", new byte[] {2});
        }
        assertThrows(IOException.class, () -> ZipCopy.rewrite(source, files.newFile("dup.apk"),
            name -> List.of(new ZipCopy.Out("same", null, false))));

        File many = files.newFile("many.apk");
        try (ZipOutputStream zip = new ZipOutputStream(Files.newOutputStream(many.toPath()))) {
            for (int i = 0; i < 70_000; i++) stored(zip, "e" + i, new byte[0]);
        }
        assertFalse(ZipCopy.rewrite(many, files.newFile("many-out.apk"), name -> List.of(new ZipCopy.Out(name, null, false))));
    }

    private static void deflated(ZipOutputStream zip, String name, byte[] content) throws IOException {
        zip.putNextEntry(new ZipEntry(name));
        zip.write(content);
        zip.closeEntry();
    }

    private static void stored(ZipOutputStream zip, String name, byte[] content) throws IOException {
        ZipEntry entry = new ZipEntry(name);
        CRC32 crc = new CRC32();
        crc.update(content);
        entry.setMethod(ZipEntry.STORED);
        entry.setSize(content.length);
        entry.setCompressedSize(content.length);
        entry.setCrc(crc.getValue());
        zip.putNextEntry(entry);
        zip.write(content);
        zip.closeEntry();
    }

    private static byte[] read(ZipFile zip, String name) throws IOException {
        try (var input = zip.getInputStream(zip.getEntry(name))) {
            return input.readAllBytes();
        }
    }
}
