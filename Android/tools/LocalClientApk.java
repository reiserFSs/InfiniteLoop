package jp.cradle.link;

import java.io.File;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;
import java.util.zip.ZipFile;

public final class LocalClientApk {
    private LocalClientApk() {}

    public static void main(String[] args) throws Exception {
        if (args.length < 5) {
            throw new IllegalArgumentException("Expected output, native library, key, certificate and APK files");
        }
        File key = new File(args[2]);
        File certificate = new File(args[3]);
        if (!key.isFile() || !certificate.isFile()) {
            throw new IllegalArgumentException("Both existing signing files are required");
        }

        byte[] shield = null;
        int apkStart = 4;
        if (args.length >= 6 && "--shield".equals(args[4])) {
            shield = Files.readAllBytes(Path.of(args[5]));
            if (shield.length == 0) {
                throw new IllegalArgumentException("shield library is empty");
            }
            apkStart = 6;
        }

        List<File> inputs = new ArrayList<>();
        for (int i = apkStart; i < args.length; i++) {
            File apk = new File(args[i]);
            try (ZipFile archive = new ZipFile(apk)) {
                if (archive.getEntry(RedTidePatcher.LIB_ANOGS_ORIG) != null
                    || archive.getEntry(RedTidePatcher.LIB_TERSAFE_ORIG) != null) {
                    throw new IllegalArgumentException("APK contains another native modification. Select the clean source APKs.");
                }
            }
            inputs.add(apk);
        }

        var keys = RedTideSigner.loadExisting(key, certificate);
        if ("--sdk-only".equals(args[1])) {
            if (inputs.size() != 1) {
                throw new IllegalArgumentException("Expected one base APK for the SDK-only patch");
            }
            File source = inputs.get(0);
            File output = new File(args[0], source.getName());
            Files.createDirectories(output.toPath().getParent());
            RedTidePatcher.patchSdkApk(source, output, "http://127.0.0.1:8080", keys);
            return;
        }

        var result = RedTidePatcher.patchApks(
            inputs, new File(args[0]), Files.readAllBytes(Path.of(args[1])), shield,
            "http://127.0.0.1:8080", keys
        );
        if (!result.patchedNative) {
            throw new IllegalArgumentException("The arm64 game library is missing from the APK set");
        }
    }
}
