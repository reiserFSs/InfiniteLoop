package jp.cradle.link;

import java.io.BufferedOutputStream;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.List;
import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import java.util.zip.CRC32;
import java.util.zip.Deflater;
import java.util.zip.DeflaterOutputStream;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipInputStream;

final class RedTidePatcher {
    static final String LIB_MAIN = "lib/arm64-v8a/libmain.so";
    static final String LIB_MAIN_ORIG = "lib/arm64-v8a/libmain_orig.so";
    static final String LIB_ANOGS = "lib/arm64-v8a/libanogs.so";
    static final String LIB_ANOGS_ORIG = "lib/arm64-v8a/libanogs_orig.so";
    static final String LIB_TERSAFE = "lib/arm64-v8a/libtersafe2.so";
    static final String LIB_TERSAFE_ORIG = "lib/arm64-v8a/libtersafe2_orig.so";
    static final String SDK_CONFIG = "assets/kr_sdk_config.json";
    static final String SDK_CONFIG_ORIG = "assets/red_tide_orig/kr_sdk_config.json";
    static final String NET_SEC_CONFIG = "res/xml/network_security_config.xml";
    static final String NET_SEC_CONFIG_ORIG = "assets/red_tide_orig/network_security_config.xml";

    private static final String[] SDK_HOST_KEYS = {
        "KR_HOST",
        "KR_HOST_STANDBY",
    };

    private static final byte[] CLEARTEXT_NSC_AXML = hexToBytes(
        "030008000801000001001c006c00000003000000000000000001000028000000" +
        "00000000000000000e0000002a0000000b0b626173652d636f6e666967001919" +
        "636c65617274657874547261666669635065726d69747465640017176e657477" +
        "6f726b2d73656375726974792d636f6e66696700800108000800000002011000" +
        "2400000002000000ffffffffffffffff02000000140014000000000000000000" +
        "020110003800000003000000ffffffffffffffff000000001400140001000000" +
        "00000000ffffffff01000000ffffffff08000012ffffffff0301100018000000" +
        "03000000ffffffffffffffff00000000030110001800000002000000ffffffff" +
        "ffffffff02000000"
    );

    static final class PatchResult {
        final List<File> signedApks;
        final boolean patchedNative;
        final boolean patchedSdkConfig;
        final boolean patchedNetSec;

        PatchResult(List<File> signedApks, boolean patchedNative, boolean patchedSdkConfig, boolean patchedNetSec) {
            this.signedApks = signedApks;
            this.patchedNative = patchedNative;
            this.patchedSdkConfig = patchedSdkConfig;
            this.patchedNetSec = patchedNetSec;
        }
    }

    static final class BackupResult {
        final List<File> cleanApks;
        final File manifestFile;

        BackupResult(List<File> cleanApks, File manifestFile) {
            this.cleanApks = cleanApks;
            this.manifestFile = manifestFile;
        }
    }

    private RedTidePatcher() {}

    static boolean isPatchedApk(File apkFile) throws IOException {
        try (ZipFile z = new ZipFile(apkFile)) {
            return z.getEntry(LIB_MAIN_ORIG) != null
                || z.getEntry(LIB_ANOGS_ORIG) != null
                || z.getEntry(LIB_TERSAFE_ORIG) != null
                || z.getEntry(SDK_CONFIG_ORIG) != null
                || z.getEntry(NET_SEC_CONFIG_ORIG) != null;
        }
    }

    static BackupResult backupCleanApks(List<File> inputApks, File backupDir) throws IOException, GeneralSecurityException {
        if (inputApks == null || inputApks.isEmpty()) {
            throw new IllegalArgumentException("inputApks empty");
        }
        if (!backupDir.isDirectory() && !backupDir.mkdirs()) {
            throw new IOException("failed to create backupDir");
        }
        List<File> copies = new ArrayList<>();
        StringBuilder manifest = new StringBuilder();
        for (File src : inputApks) {
            if (isPatchedApk(src)) {
                throw new IllegalStateException("already patched: " + src.getName());
            }
            File dst = new File(backupDir, src.getName());
            String sha = copyFileWithSha256(src, dst);
            copies.add(dst);
            manifest.append(sha).append("  ").append(src.getName()).append('\n');
        }
        File mf = new File(backupDir, "SHA256SUMS");
        try (FileOutputStream out = new FileOutputStream(mf)) {
            out.write(manifest.toString().getBytes(StandardCharsets.UTF_8));
        }
        return new BackupResult(copies, mf);
    }

    static boolean verifyBackup(File backupDir) throws IOException, GeneralSecurityException {
        File mf = new File(backupDir, "SHA256SUMS");
        if (!mf.isFile()) {
            return false;
        }
        String text = new String(readFileBytes(mf), StandardCharsets.UTF_8);
        String[] lines = text.split("\n");
        int count = 0;
        for (String raw : lines) {
            String line = raw.trim();
            if (line.isEmpty()) {
                continue;
            }
            int sep = line.indexOf("  ");
            if (sep <= 0) {
                return false;
            }
            String expected = line.substring(0, sep).toLowerCase(Locale.ROOT);
            String name = line.substring(sep + 2);
            File f = new File(backupDir, name);
            if (!f.isFile() || isPatchedApk(f)) {
                return false;
            }
            if (!expected.equals(sha256Hex(f))) {
                return false;
            }
            count++;
        }
        return count > 0;
    }

    static byte[] extractCleanLibMain(File archiveFile) throws IOException {
        try (ZipFile z = new ZipFile(archiveFile)) {
            if (z.getEntry(LIB_MAIN_ORIG) != null) {
                throw new IllegalArgumentException("archive is already patched");
            }
            ZipEntry direct = z.getEntry(LIB_MAIN);
            if (direct != null) {
                byte[] so = readEntry(z, direct);
                validateCleanElf(so);
                return so;
            }
            Enumeration<? extends ZipEntry> entries = z.entries();
            while (entries.hasMoreElements()) {
                ZipEntry e = entries.nextElement();
                String n = e.getName();
                if (!e.isDirectory() && n.endsWith(".apk")) {
                    byte[] innerApk = readEntry(z, e);
                    byte[] found = extractLibMainFromZipBytes(innerApk);
                    if (found != null) {
                        validateCleanElf(found);
                        return found;
                    }
                }
            }
        }
        throw new IOException("clean libmain.so not found");
    }

    static PatchResult patchApks(
        List<File> inputApks,
        File outputDir,
        byte[] redTideSo,
        String origin,
        RedTideSigner.KeyMaterial keys
    ) throws IOException, GeneralSecurityException {
        return patchApks(inputApks, outputDir, redTideSo, null, origin, keys);
    }

    static PatchResult patchApks(
        List<File> inputApks,
        File outputDir,
        byte[] redTideSo,
        byte[] shieldSo,
        String origin,
        RedTideSigner.KeyMaterial keys
    ) throws IOException, GeneralSecurityException {
        if (inputApks == null || inputApks.isEmpty()) {
            throw new IllegalArgumentException("inputApks empty");
        }
        if (redTideSo == null || redTideSo.length == 0) {
            throw new IllegalArgumentException("redTideSo empty");
        }
        String normalizedOrigin = normalizeOrigin(origin);
        if (!outputDir.isDirectory() && !outputDir.mkdirs()) {
            throw new IOException("failed to create outputDir");
        }

        List<File> outputs = new ArrayList<>();
        boolean patchedNative = false;
        boolean patchedSdk = false;
        boolean patchedNsc = false;

        for (File src : inputApks) {
            File outFile = new File(outputDir, src.getName());
            boolean[] flags = rewriteSingleApk(src, outFile, redTideSo, shieldSo, normalizedOrigin);
            patchedNative |= flags[0];
            patchedSdk |= flags[1];
            patchedNsc |= flags[2];
            RedTideSigner.signV2(outFile, keys);
            outputs.add(outFile);
        }
        return new PatchResult(outputs, patchedNative, patchedSdk, patchedNsc);
    }

    static void patchSdkApk(File source, File output, String origin, RedTideSigner.KeyMaterial keys)
            throws IOException, GeneralSecurityException {
        if (source.getCanonicalFile().equals(output.getCanonicalFile())) {
            throw new IOException("Output must not replace the source APK");
        }
        boolean[] flags = rewriteSingleApk(source, output, null, null, normalizeOrigin(origin));
        if (!flags[1]) {
            throw new IOException("The APK does not contain the SDK configuration");
        }
        RedTideSigner.signV2(output, keys);
    }

    static List<File> unpatchApks(
        List<File> patchedApks,
        File outputDir,
        byte[] cleanLibMainOverride,
        RedTideSigner.KeyMaterial keys
    ) throws IOException, GeneralSecurityException {
        if (patchedApks == null || patchedApks.isEmpty()) {
            throw new IllegalArgumentException("patchedApks empty");
        }
        if (cleanLibMainOverride != null) {
            validateCleanElf(cleanLibMainOverride);
        }
        if (!outputDir.isDirectory() && !outputDir.mkdirs()) {
            throw new IOException("failed to create outputDir");
        }
        List<File> outputs = new ArrayList<>();
        for (File src : patchedApks) {
            File outFile = new File(outputDir, src.getName());
            restoreSingleApk(src, outFile, cleanLibMainOverride);
            if (keys != null) {
                RedTideSigner.signV2(outFile, keys);
            }
            outputs.add(outFile);
        }
        return outputs;
    }

    static String rewriteSdkConfigJson(String json, String origin) {
        String base = normalizeOrigin(origin);
        String current = json;
        for (String key : SDK_HOST_KEYS) {
            Pattern p = Pattern.compile("(\"" + Pattern.quote(key) + "\"\\s*:\\s*\")https?://[^\"/]+([^\"]*)(\")");
            Matcher m = p.matcher(current);
            StringBuffer sb = new StringBuffer();
            while (m.find()) {
                String pathSuffix = m.group(2);
                String replacement = Matcher.quoteReplacement(m.group(1) + base + pathSuffix + m.group(3));
                m.appendReplacement(sb, replacement);
            }
            m.appendTail(sb);
            current = sb.toString();
        }
        return current;
    }

    private static boolean[] rewriteSingleApk(
        File srcApk,
        File dstApk,
        byte[] redTideSo,
        byte[] shieldSo,
        String origin
    ) throws IOException {
        boolean patchedNative = false;
        boolean patchedSdk = false;
        boolean patchedNsc = false;
        boolean useShield = shieldSo != null && shieldSo.length > 0;

        try (ZipFile zipIn = new ZipFile(srcApk)) {
            boolean hasMain = redTideSo != null && zipIn.getEntry(LIB_MAIN) != null;
            boolean hasAnogs = useShield && zipIn.getEntry(LIB_ANOGS) != null;
            boolean hasTersafe = useShield && zipIn.getEntry(LIB_TERSAFE) != null;
            boolean hasSdk = zipIn.getEntry(SDK_CONFIG) != null;
            ZipEntry nscEntry = zipIn.getEntry(NET_SEC_CONFIG);
            boolean needsNsc = redTideSo != null && nscEntry != null &&
                !java.util.Arrays.equals(readEntry(zipIn, nscEntry), CLEARTEXT_NSC_AXML);
            boolean needsRawRepair = zipIn.stream().anyMatch(entry -> !entry.isDirectory()
                && entry.getMethod() != ZipEntry.STORED && isRawResource(entry.getName()));
            boolean needsSignatureCleanup = zipIn.stream().anyMatch(entry -> isSignatureEntry(entry.getName()));
            if (!hasMain && !hasAnogs && !hasTersafe && !hasSdk && !needsNsc && !needsRawRepair && !needsSignatureCleanup) {
                copyRawFile(srcApk, dstApk);
                return new boolean[]{false, false, false};
            }
            boolean alreadyHasOrigMain = zipIn.getEntry(LIB_MAIN_ORIG) != null;
            boolean alreadyHasOrigAnogs = zipIn.getEntry(LIB_ANOGS_ORIG) != null;
            boolean alreadyHasOrigTersafe = zipIn.getEntry(LIB_TERSAFE_ORIG) != null;
            boolean alreadyHasOrigSdk = zipIn.getEntry(SDK_CONFIG_ORIG) != null;
            boolean alreadyHasOrigNsc = zipIn.getEntry(NET_SEC_CONFIG_ORIG) != null;

            try (CleanZipWriter zipOut = new CleanZipWriter(dstApk)) {
                Enumeration<? extends ZipEntry> entries = zipIn.entries();
                while (entries.hasMoreElements()) {
                    ZipEntry entry = entries.nextElement();
                    String name = entry.getName();
                    if (isSignatureEntry(name)) {
                        continue;
                    }
                    if (hasMain && LIB_MAIN.equals(name)) {
                        if (!alreadyHasOrigMain) {
                            byte[] origMain = readEntry(zipIn, entry);
                            writeEntry(zipOut, LIB_MAIN_ORIG, origMain, entry.getMethod());
                        }
                        writeEntry(zipOut, LIB_MAIN, redTideSo, entry.getMethod());
                        patchedNative = true;
                        continue;
                    }
                    if (hasAnogs && LIB_ANOGS.equals(name)) {
                        if (!alreadyHasOrigAnogs) {
                            byte[] origAnogs = readEntry(zipIn, entry);
                            writeEntry(zipOut, LIB_ANOGS_ORIG, origAnogs, entry.getMethod());
                        }
                        writeEntry(zipOut, LIB_ANOGS, shieldSo, entry.getMethod());
                        patchedNative = true;
                        continue;
                    }
                    if (hasTersafe && LIB_TERSAFE.equals(name)) {
                        if (!alreadyHasOrigTersafe) {
                            byte[] origTersafe = readEntry(zipIn, entry);
                            writeEntry(zipOut, LIB_TERSAFE_ORIG, origTersafe, entry.getMethod());
                        }
                        writeEntry(zipOut, LIB_TERSAFE, shieldSo, entry.getMethod());
                        patchedNative = true;
                        continue;
                    }
                    if (SDK_CONFIG.equals(name)) {
                        byte[] rawBytes = readEntry(zipIn, entry);
                        if (!alreadyHasOrigSdk) {
                            writeEntry(zipOut, SDK_CONFIG_ORIG, rawBytes, ZipEntry.DEFLATED);
                        }
                        String raw = new String(rawBytes, StandardCharsets.UTF_8);
                        String rewritten = rewriteSdkConfigJson(raw, origin);
                        writeEntry(zipOut, name, rewritten.getBytes(StandardCharsets.UTF_8), entry.getMethod());
                        patchedSdk = true;
                        continue;
                    }
                    if (redTideSo != null && NET_SEC_CONFIG.equals(name)) {
                        byte[] origNsc = readEntry(zipIn, entry);
                        if (!java.util.Arrays.equals(origNsc, CLEARTEXT_NSC_AXML)) {
                            if (!alreadyHasOrigNsc) {
                                writeEntry(zipOut, NET_SEC_CONFIG_ORIG, origNsc, ZipEntry.DEFLATED);
                            }
                            writeEntry(zipOut, name, CLEARTEXT_NSC_AXML, entry.getMethod());
                            patchedNsc = true;
                        } else {
                            writeEntry(zipOut, name, origNsc, entry.getMethod());
                        }
                        continue;
                    }
                    copyEntry(zipIn, entry, zipOut);
                }
            }
        }
        return new boolean[]{patchedNative, patchedSdk, patchedNsc};
    }

    private static void restoreSingleApk(
        File srcApk,
        File dstApk,
        byte[] cleanLibMainOverride
    ) throws IOException {
        try (ZipFile zipIn = new ZipFile(srcApk)) {
            ZipEntry origMainEntry = zipIn.getEntry(LIB_MAIN_ORIG);
            ZipEntry origAnogsEntry = zipIn.getEntry(LIB_ANOGS_ORIG);
            ZipEntry origTersafeEntry = zipIn.getEntry(LIB_TERSAFE_ORIG);
            ZipEntry origSdkEntry = zipIn.getEntry(SDK_CONFIG_ORIG);
            ZipEntry origNscEntry = zipIn.getEntry(NET_SEC_CONFIG_ORIG);

            byte[] restoredMain = cleanLibMainOverride != null
                ? cleanLibMainOverride
                : (origMainEntry != null ? readEntry(zipIn, origMainEntry) : null);
            byte[] restoredAnogs = origAnogsEntry != null ? readEntry(zipIn, origAnogsEntry) : null;
            byte[] restoredTersafe = origTersafeEntry != null ? readEntry(zipIn, origTersafeEntry) : null;
            byte[] restoredSdk = origSdkEntry != null ? readEntry(zipIn, origSdkEntry) : null;
            byte[] restoredNsc = origNscEntry != null ? readEntry(zipIn, origNscEntry) : null;

            try (CleanZipWriter zipOut = new CleanZipWriter(dstApk)) {
                Enumeration<? extends ZipEntry> entries = zipIn.entries();
                while (entries.hasMoreElements()) {
                    ZipEntry entry = entries.nextElement();
                    String name = entry.getName();
                    if (isSignatureEntry(name)
                        || LIB_MAIN_ORIG.equals(name)
                        || LIB_ANOGS_ORIG.equals(name)
                        || LIB_TERSAFE_ORIG.equals(name)
                        || SDK_CONFIG_ORIG.equals(name)
                        || NET_SEC_CONFIG_ORIG.equals(name)) {
                        continue;
                    }
                    if (LIB_MAIN.equals(name) && restoredMain != null) {
                        writeEntry(zipOut, LIB_MAIN, restoredMain, entry.getMethod());
                        continue;
                    }
                    if (LIB_ANOGS.equals(name) && restoredAnogs != null) {
                        writeEntry(zipOut, LIB_ANOGS, restoredAnogs, entry.getMethod());
                        continue;
                    }
                    if (LIB_TERSAFE.equals(name) && restoredTersafe != null) {
                        writeEntry(zipOut, LIB_TERSAFE, restoredTersafe, entry.getMethod());
                        continue;
                    }
                    if (SDK_CONFIG.equals(name) && restoredSdk != null) {
                        writeEntry(zipOut, SDK_CONFIG, restoredSdk, entry.getMethod());
                        continue;
                    }
                    if (NET_SEC_CONFIG.equals(name) && restoredNsc != null) {
                        writeEntry(zipOut, NET_SEC_CONFIG, restoredNsc, entry.getMethod());
                        continue;
                    }
                    copyEntry(zipIn, entry, zipOut);
                }
            }
        }
    }

    private static byte[] extractLibMainFromZipBytes(byte[] zipBytes) throws IOException {
        boolean hasOrig = false;
        byte[] mainBytes = null;
        try (ZipInputStream zin = new ZipInputStream(new ByteArrayInputStream(zipBytes))) {
            ZipEntry e;
            while ((e = zin.getNextEntry()) != null) {
                if (LIB_MAIN_ORIG.equals(e.getName())) {
                    hasOrig = true;
                } else if (LIB_MAIN.equals(e.getName())) {
                    mainBytes = readAllStream(zin);
                }
                zin.closeEntry();
            }
        }
        if (hasOrig) {
            throw new IllegalArgumentException("inner apk is already patched");
        }
        return mainBytes;
    }

    private static void validateCleanElf(byte[] so) throws IOException {
        if (so == null || so.length < 64
            || so[0] != 0x7f || so[1] != 'E' || so[2] != 'L' || so[3] != 'F') {
            throw new IOException("invalid ELF header");
        }
        String ascii = new String(so, StandardCharsets.ISO_8859_1);
        if (ascii.contains("libmain_orig.so") || ascii.contains("RedTide")) {
            throw new IOException("ELF contains RedTide patch marker");
        }
    }

    private static boolean isSignatureEntry(String name) {
        if (name.equals("stamp-cert-sha256")) {
            return true;
        }
        if (!name.startsWith("META-INF/")) {
            return false;
        }
        String leaf = name.substring("META-INF/".length());
        if (leaf.contains("/")) {
            return false;
        }
        String upper = leaf.toUpperCase(Locale.ROOT);
        return upper.equals("MANIFEST.MF")
            || upper.endsWith(".SF")
            || upper.endsWith(".RSA")
            || upper.endsWith(".DSA")
            || upper.endsWith(".EC");
    }

    private static boolean isRawResource(String name) {
        return name.startsWith("res/raw/") || (name.startsWith("res/raw-") && name.indexOf('/', 8) >= 0);
    }

    private static void copyEntry(ZipFile zipIn, ZipEntry entry, CleanZipWriter zipOut) throws IOException {
        if (entry.isDirectory()) {
            zipOut.writeEntry(entry.getName(), new byte[0], ZipEntry.STORED);
            return;
        }
        byte[] data = readEntry(zipIn, entry);
        int method = entry.getMethod() == ZipEntry.STORED ? ZipEntry.STORED : ZipEntry.DEFLATED;
        zipOut.writeEntry(entry.getName(), data, method);
    }

    private static void writeEntry(CleanZipWriter zipOut, String name, byte[] data, int method) throws IOException {
        zipOut.writeEntry(name, data, method == ZipEntry.STORED ? ZipEntry.STORED : ZipEntry.DEFLATED);
    }

    private static final class CleanZipWriter implements AutoCloseable {
        private static final class Record {
            final byte[] nameBytes;
            final int method;
            final long crc;
            final int compSize;
            final int uncompSize;
            final long localOffset;

            Record(byte[] nameBytes, int method, long crc, int compSize, int uncompSize, long localOffset) {
                this.nameBytes = nameBytes;
                this.method = method;
                this.crc = crc;
                this.compSize = compSize;
                this.uncompSize = uncompSize;
                this.localOffset = localOffset;
            }
        }

        private final BufferedOutputStream out;
        private final List<Record> records = new ArrayList<>();
        private long offset = 0;

        CleanZipWriter(File dst) throws IOException {
            this.out = new BufferedOutputStream(new FileOutputStream(dst), 262144);
        }

        void writeEntry(String name, byte[] raw, int method) throws IOException {
            if (isRawResource(name)) {
                method = ZipEntry.STORED;
            }
            byte[] nameBytes = name.getBytes(StandardCharsets.UTF_8);
            CRC32 crc32 = new CRC32();
            crc32.update(raw);
            long crc = crc32.getValue();
            byte[] payload;
            if (method == ZipEntry.STORED) {
                payload = raw;
            } else {
                ByteArrayOutputStream baos = new ByteArrayOutputStream(raw.length / 2 + 64);
                Deflater deflater = new Deflater(Deflater.DEFAULT_COMPRESSION, true);
                try (DeflaterOutputStream dos = new DeflaterOutputStream(baos, deflater)) {
                    dos.write(raw);
                } finally {
                    deflater.end();
                }
                payload = baos.toByteArray();
            }

            int padLen = 0;
            if (method == ZipEntry.STORED && payload.length > 0) {
                int align = name.endsWith(".so") ? 16384 : 4;
                long dataStart = offset + 30 + nameBytes.length;
                int rem = (int) (dataStart % align);
                if (rem != 0) {
                    padLen = align - rem;
                }
            }

            long localOffset = offset;
            writeU32(0x04034b50L);
            writeU16(20);
            writeU16(0);
            writeU16(method);
            writeU16(0);
            writeU16(0);
            writeU32(crc);
            writeU32(payload.length);
            writeU32(raw.length);
            writeU16(nameBytes.length);
            writeU16(padLen);
            out.write(nameBytes);
            for (int i = 0; i < padLen; i++) {
                out.write(0);
            }
            out.write(payload);
            offset += 30L + nameBytes.length + padLen + payload.length;
            records.add(new Record(nameBytes, method, crc, payload.length, raw.length, localOffset));
        }

        @Override
        public void close() throws IOException {
            long cdStart = offset;
            for (Record r : records) {
                writeU32(0x02014b50L);
                writeU16(20);
                writeU16(20);
                writeU16(0);
                writeU16(r.method);
                writeU16(0);
                writeU16(0);
                writeU32(r.crc);
                writeU32(r.compSize);
                writeU32(r.uncompSize);
                writeU16(r.nameBytes.length);
                writeU16(0);
                writeU16(0);
                writeU16(0);
                writeU16(0);
                writeU32(0);
                writeU32(r.localOffset);
                out.write(r.nameBytes);
                offset += 46L + r.nameBytes.length;
            }
            long cdSize = offset - cdStart;
            writeU32(0x06054b50L);
            writeU16(0);
            writeU16(0);
            writeU16(records.size());
            writeU16(records.size());
            writeU32(cdSize);
            writeU32(cdStart);
            writeU16(0);
            out.close();
        }

        private void writeU16(int v) throws IOException {
            out.write(v & 0xff);
            out.write((v >>> 8) & 0xff);
        }

        private void writeU32(long v) throws IOException {
            out.write((int) (v & 0xff));
            out.write((int) ((v >>> 8) & 0xff));
            out.write((int) ((v >>> 16) & 0xff));
            out.write((int) ((v >>> 24) & 0xff));
        }
    }

    private static byte[] readEntry(ZipFile zipIn, ZipEntry entry) throws IOException {
        try (InputStream in = zipIn.getInputStream(entry)) {
            return readAllStream(in);
        }
    }

    private static byte[] readAllStream(InputStream in) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        byte[] buf = new byte[16384];
        int n;
        while ((n = in.read(buf)) > 0) {
            out.write(buf, 0, n);
        }
        return out.toByteArray();
    }

    private static byte[] readFileBytes(File f) throws IOException {
        try (FileInputStream in = new FileInputStream(f)) {
            return readAllStream(in);
        }
    }

    private static void copyRawFile(File src, File dst) throws IOException {
        try (FileInputStream in = new FileInputStream(src);
             FileOutputStream out = new FileOutputStream(dst)) {
            byte[] buf = new byte[262144];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
            }
        }
    }

    private static String copyFileWithSha256(File src, File dst) throws IOException, GeneralSecurityException {
        MessageDigest md = MessageDigest.getInstance("SHA-256");
        try (FileInputStream in = new FileInputStream(src);
             FileOutputStream out = new FileOutputStream(dst)) {
            byte[] buf = new byte[65536];
            int n;
            while ((n = in.read(buf)) > 0) {
                md.update(buf, 0, n);
                out.write(buf, 0, n);
            }
        }
        return toHex(md.digest());
    }

    private static String sha256Hex(File f) throws IOException, GeneralSecurityException {
        MessageDigest md = MessageDigest.getInstance("SHA-256");
        try (FileInputStream in = new FileInputStream(f)) {
            byte[] buf = new byte[65536];
            int n;
            while ((n = in.read(buf)) > 0) {
                md.update(buf, 0, n);
            }
        }
        return toHex(md.digest());
    }

    private static String toHex(byte[] bytes) {
        StringBuilder sb = new StringBuilder(bytes.length * 2);
        for (byte b : bytes) {
            sb.append(Character.forDigit((b >>> 4) & 0xf, 16));
            sb.append(Character.forDigit(b & 0xf, 16));
        }
        return sb.toString();
    }

    private static String normalizeOrigin(String origin) {
        String s = origin == null ? "http://127.0.0.1:8080" : origin.trim();
        while (s.endsWith("/")) {
            s = s.substring(0, s.length() - 1);
        }
        if (!s.startsWith("http://") && !s.startsWith("https://")) {
            throw new IllegalArgumentException("invalid origin");
        }
        return s;
    }

    private static byte[] hexToBytes(String hex) {
        int len = hex.length();
        byte[] out = new byte[len / 2];
        for (int i = 0; i < len; i += 2) {
            out[i / 2] = (byte) ((Character.digit(hex.charAt(i), 16) << 4) + Character.digit(hex.charAt(i + 1), 16));
        }
        return out;
    }
}
