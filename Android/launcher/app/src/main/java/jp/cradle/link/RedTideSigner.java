package jp.cradle.link;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.math.BigInteger;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.PublicKey;
import java.security.SecureRandom;
import java.security.Signature;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.security.spec.PKCS8EncodedKeySpec;
import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.Locale;
import java.util.TimeZone;

final class RedTideSigner {
    private static final int SIG_ALG_RSA_PKCS1_V1_5_SHA256 = 0x0103;
    private static final int APK_SIG_SCHEME_V2_BLOCK_ID = 0x7109871a;
    private static final byte[] APK_SIG_BLOCK_MAGIC = "APK Sig Block 42".getBytes(StandardCharsets.US_ASCII);
    private static final int CHUNK_SIZE = 1024 * 1024;

    static final class KeyMaterial {
        final PrivateKey privateKey;
        final PublicKey publicKey;
        final byte[] certDer;

        KeyMaterial(PrivateKey privateKey, PublicKey publicKey, byte[] certDer) {
            this.privateKey = privateKey;
            this.publicKey = publicKey;
            this.certDer = certDer;
        }
    }

    private RedTideSigner() {}

    static KeyMaterial loadOrCreate(File keyFile, File certFile) throws IOException, GeneralSecurityException {
        if (keyFile.isFile() && certFile.isFile()) {
            return loadExisting(keyFile, certFile);
        }
        KeyPairGenerator kpg = KeyPairGenerator.getInstance("RSA");
        kpg.initialize(2048, new SecureRandom());
        KeyPair kp = kpg.generateKeyPair();
        byte[] certDer = buildSelfSignedCert(kp);
        File parent = keyFile.getParentFile();
        if (parent != null && !parent.isDirectory()) {
            parent.mkdirs();
        }
        writeAll(keyFile, kp.getPrivate().getEncoded());
        writeAll(certFile, certDer);
        return new KeyMaterial(kp.getPrivate(), kp.getPublic(), certDer);
    }

    static KeyMaterial loadExisting(File keyFile, File certFile) throws IOException, GeneralSecurityException {
        byte[] keyBytes = readAll(keyFile);
        byte[] certBytes = readAll(certFile);
        PrivateKey privateKey = KeyFactory.getInstance("RSA").generatePrivate(new PKCS8EncodedKeySpec(keyBytes));
        X509Certificate cert = (X509Certificate) CertificateFactory.getInstance("X.509")
            .generateCertificate(new ByteArrayInputStream(certBytes));
        return new KeyMaterial(privateKey, cert.getPublicKey(), certBytes);
    }

    static void signV2(File apkFile, KeyMaterial keys) throws IOException, GeneralSecurityException {
        try (RandomAccessFile raf = new RandomAccessFile(apkFile, "rw")) {
            long fileLen = raf.length();
            long eocdOffset = findEocdOffset(raf, fileLen);
            if (eocdOffset < 0) {
                throw new IOException("EOCD not found");
            }
            raf.seek(eocdOffset + 12);
            byte[] cdMeta = new byte[8];
            raf.readFully(cdMeta);
            ByteBuffer bb = ByteBuffer.wrap(cdMeta).order(ByteOrder.LITTLE_ENDIAN);
            long cdSize = Integer.toUnsignedLong(bb.getInt());
            long cdOffset = Integer.toUnsignedLong(bb.getInt());

            long contentEnd = stripExistingSigningBlock(raf, cdOffset);
            byte[] cdBytes = new byte[(int) cdSize];
            raf.seek(cdOffset);
            raf.readFully(cdBytes);

            int eocdLen = (int) (fileLen - eocdOffset);
            byte[] eocdBytes = new byte[eocdLen];
            raf.seek(eocdOffset);
            raf.readFully(eocdBytes);

            byte[] eocdForDigest = eocdBytes.clone();
            ByteBuffer.wrap(eocdForDigest).order(ByteOrder.LITTLE_ENDIAN).putInt(16, (int) contentEnd);

            byte[] contentDigest = computeApkDigest(raf, contentEnd, cdBytes, eocdForDigest);
            byte[] signedData = buildSignedData(contentDigest, keys.certDer);

            Signature sig = Signature.getInstance("SHA256withRSA");
            sig.initSign(keys.privateKey);
            sig.update(signedData);
            byte[] sigBytes = sig.sign();

            byte[] signer = buildSigner(signedData, sigBytes, keys.publicKey.getEncoded());
            byte[] v2Value = lengthPrefixed(lengthPrefixed(signer));
            byte[] sigBlock = buildApkSigningBlock(v2Value);

            long newCdOffset = contentEnd + sigBlock.length;
            ByteBuffer.wrap(eocdBytes).order(ByteOrder.LITTLE_ENDIAN).putInt(16, (int) newCdOffset);

            raf.seek(contentEnd);
            raf.write(sigBlock);
            raf.write(cdBytes);
            raf.write(eocdBytes);
            raf.setLength(newCdOffset + cdBytes.length + eocdBytes.length);
        }
    }

    private static long stripExistingSigningBlock(RandomAccessFile raf, long cdOffset) throws IOException {
        if (cdOffset < 32) {
            return cdOffset;
        }
        byte[] footer = new byte[24];
        raf.seek(cdOffset - 24);
        raf.readFully(footer);
        for (int i = 0; i < 16; i++) {
            if (footer[8 + i] != APK_SIG_BLOCK_MAGIC[i]) {
                return cdOffset;
            }
        }
        long blockSize = ByteBuffer.wrap(footer, 0, 8).order(ByteOrder.LITTLE_ENDIAN).getLong();
        long start = cdOffset - blockSize - 8;
        if (start < 0 || start >= cdOffset) {
            return cdOffset;
        }
        return start;
    }

    private static long findEocdOffset(RandomAccessFile raf, long fileLen) throws IOException {
        long maxSearch = Math.min(fileLen, 65535 + 22);
        byte[] buf = new byte[(int) maxSearch];
        long start = fileLen - maxSearch;
        raf.seek(start);
        raf.readFully(buf);
        for (int i = buf.length - 22; i >= 0; i--) {
            if (buf[i] == 0x50 && buf[i + 1] == 0x4b && buf[i + 2] == 0x05 && buf[i + 3] == 0x06) {
                int commentLen = (buf[i + 20] & 0xff) | ((buf[i + 21] & 0xff) << 8);
                if (i + 22 + commentLen == buf.length) {
                    return start + i;
                }
            }
        }
        return -1;
    }

    private static byte[] computeApkDigest(RandomAccessFile raf, long section1Len, byte[] cd, byte[] eocd) throws IOException, GeneralSecurityException {
        int c1 = chunkCount(section1Len);
        int c2 = chunkCount(cd.length);
        int c3 = chunkCount(eocd.length);
        int totalChunks = c1 + c2 + c3;

        ByteBuffer top = ByteBuffer.allocate(5 + totalChunks * 32).order(ByteOrder.LITTLE_ENDIAN);
        top.put((byte) 0x5a);
        top.putInt(totalChunks);

        MessageDigest md = MessageDigest.getInstance("SHA-256");
        byte[] buf = new byte[65536];
        long pos = 0;
        while (pos < section1Len) {
            int chunkLen = (int) Math.min(CHUNK_SIZE, section1Len - pos);
            md.reset();
            md.update(chunkHeader(chunkLen));
            raf.seek(pos);
            int rem = chunkLen;
            while (rem > 0) {
                int n = raf.read(buf, 0, Math.min(buf.length, rem));
                if (n <= 0) {
                    throw new IOException("unexpected EOF");
                }
                md.update(buf, 0, n);
                rem -= n;
            }
            top.put(md.digest());
            pos += chunkLen;
        }
        digestByteArrayChunks(cd, md, top);
        digestByteArrayChunks(eocd, md, top);

        md.reset();
        return md.digest(top.array());
    }

    private static void digestByteArrayChunks(byte[] data, MessageDigest md, ByteBuffer out) {
        int pos = 0;
        while (pos < data.length) {
            int len = Math.min(CHUNK_SIZE, data.length - pos);
            md.reset();
            md.update(chunkHeader(len));
            md.update(data, pos, len);
            out.put(md.digest());
            pos += len;
        }
    }

    private static byte[] chunkHeader(int len) {
        ByteBuffer b = ByteBuffer.allocate(5).order(ByteOrder.LITTLE_ENDIAN);
        b.put((byte) 0xa5);
        b.putInt(len);
        return b.array();
    }

    private static int chunkCount(long size) {
        return (int) ((size + CHUNK_SIZE - 1) / CHUNK_SIZE);
    }

    private static byte[] buildSignedData(byte[] digest, byte[] certDer) throws IOException {
        ByteArrayOutputStream digPair = new ByteArrayOutputStream();
        writeLeInt(digPair, SIG_ALG_RSA_PKCS1_V1_5_SHA256);
        writeLenPrefixed(digPair, digest);
        byte[] digests = lengthPrefixed(digPair.toByteArray());
        byte[] certs = lengthPrefixed(certDer);
        byte[] attrs = new byte[0];

        ByteArrayOutputStream out = new ByteArrayOutputStream();
        writeLenPrefixed(out, digests);
        writeLenPrefixed(out, certs);
        writeLenPrefixed(out, attrs);
        return out.toByteArray();
    }

    private static byte[] buildSigner(byte[] signedData, byte[] sigBytes, byte[] pubKeyDer) throws IOException {
        ByteArrayOutputStream sigPair = new ByteArrayOutputStream();
        writeLeInt(sigPair, SIG_ALG_RSA_PKCS1_V1_5_SHA256);
        writeLenPrefixed(sigPair, sigBytes);
        byte[] sigs = lengthPrefixed(sigPair.toByteArray());

        ByteArrayOutputStream out = new ByteArrayOutputStream();
        writeLenPrefixed(out, signedData);
        writeLenPrefixed(out, sigs);
        writeLenPrefixed(out, pubKeyDer);
        return out.toByteArray();
    }

    private static byte[] buildApkSigningBlock(byte[] v2Value) throws IOException {
        int pairPayloadLen = 4 + v2Value.length;
        int pairLen = 8 + pairPayloadLen;
        int totalBody = pairLen + 8 + 16;
        int padNeeded = (4096 - ((8 + totalBody) % 4096)) % 4096;
        int padPairLen = 0;
        byte[] padPair = null;
        if (padNeeded > 0) {
            if (padNeeded < 12) {
                padNeeded += 4096;
            }
            int padDataLen = padNeeded - 12;
            ByteArrayOutputStream ps = new ByteArrayOutputStream();
            writeLeLong(ps, 4L + padDataLen);
            writeLeInt(ps, 0x42726577);
            ps.write(new byte[padDataLen]);
            padPair = ps.toByteArray();
            padPairLen = padPair.length;
        }
        long blockSize = (long) pairLen + padPairLen + 8L + 16L;
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        writeLeLong(out, blockSize);
        writeLeLong(out, pairPayloadLen);
        writeLeInt(out, APK_SIG_SCHEME_V2_BLOCK_ID);
        out.write(v2Value);
        if (padPair != null) {
            out.write(padPair);
        }
        writeLeLong(out, blockSize);
        out.write(APK_SIG_BLOCK_MAGIC);
        return out.toByteArray();
    }

    private static byte[] lengthPrefixed(byte[] data) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream(4 + data.length);
        writeLenPrefixed(out, data);
        return out.toByteArray();
    }

    private static void writeLenPrefixed(ByteArrayOutputStream out, byte[] data) throws IOException {
        writeLeInt(out, data.length);
        out.write(data);
    }

    private static void writeLeInt(ByteArrayOutputStream out, int v) {
        out.write(v & 0xff);
        out.write((v >>> 8) & 0xff);
        out.write((v >>> 16) & 0xff);
        out.write((v >>> 24) & 0xff);
    }

    private static void writeLeLong(ByteArrayOutputStream out, long v) {
        for (int i = 0; i < 8; i++) {
            out.write((int) ((v >>> (i * 8)) & 0xff));
        }
    }

    private static byte[] buildSelfSignedCert(KeyPair kp) throws IOException, GeneralSecurityException {
        byte[] version = derExplicit(0, derInt(BigInteger.valueOf(2)));
        byte[] serial = derInt(new BigInteger(63, new SecureRandom()).abs().add(BigInteger.ONE));
        byte[] sha256RsaAlg = derSeq(derOid(new int[]{1, 2, 840, 113549, 1, 1, 11}), derNull());
        byte[] name = derSeq(
            derSet(derSeq(derOid(new int[]{2, 5, 4, 3}), derUtf8("Red Tide"))),
            derSet(derSeq(derOid(new int[]{2, 5, 4, 10}), derUtf8("Cradle")))
        );
        long now = System.currentTimeMillis();
        byte[] validity = derSeq(
            derUtcTime(new Date(now - 86400000L)),
            derGenTime(new Date(now + 86400000L * 3650L))
        );
        byte[] spki = kp.getPublic().getEncoded();
        byte[] tbs = derSeq(version, serial, sha256RsaAlg, name, validity, name, spki);

        Signature sig = Signature.getInstance("SHA256withRSA");
        sig.initSign(kp.getPrivate());
        sig.update(tbs);
        byte[] sigBits = derBitString(sig.sign());
        return derSeq(tbs, sha256RsaAlg, sigBits);
    }

    private static byte[] derTag(int tag, byte[] content) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        out.write(tag);
        int len = content.length;
        if (len < 128) {
            out.write(len);
        } else if (len < 256) {
            out.write(0x81);
            out.write(len);
        } else if (len < 65536) {
            out.write(0x82);
            out.write((len >>> 8) & 0xff);
            out.write(len & 0xff);
        } else {
            out.write(0x83);
            out.write((len >>> 16) & 0xff);
            out.write((len >>> 8) & 0xff);
            out.write(len & 0xff);
        }
        out.write(content, 0, content.length);
        return out.toByteArray();
    }

    private static byte[] derSeq(byte[]... items) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        for (byte[] item : items) {
            out.write(item);
        }
        return derTag(0x30, out.toByteArray());
    }

    private static byte[] derSet(byte[]... items) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        for (byte[] item : items) {
            out.write(item);
        }
        return derTag(0x31, out.toByteArray());
    }

    private static byte[] derExplicit(int tagNo, byte[] inner) {
        return derTag(0xa0 | tagNo, inner);
    }

    private static byte[] derInt(BigInteger v) {
        return derTag(0x02, v.toByteArray());
    }

    private static byte[] derNull() {
        return new byte[]{0x05, 0x00};
    }

    private static byte[] derUtf8(String s) {
        return derTag(0x0c, s.getBytes(StandardCharsets.UTF_8));
    }

    private static byte[] derBitString(byte[] bytes) {
        byte[] out = new byte[bytes.length + 1];
        out[0] = 0;
        System.arraycopy(bytes, 0, out, 1, bytes.length);
        return derTag(0x03, out);
    }

    private static byte[] derOid(int[] arcs) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        out.write(arcs[0] * 40 + arcs[1]);
        for (int i = 2; i < arcs.length; i++) {
            int v = arcs[i];
            byte[] tmp = new byte[5];
            int idx = 4;
            tmp[idx--] = (byte) (v & 0x7f);
            v >>>= 7;
            while (v > 0) {
                tmp[idx--] = (byte) ((v & 0x7f) | 0x80);
                v >>>= 7;
            }
            out.write(tmp, idx + 1, 4 - idx);
        }
        return derTag(0x06, out.toByteArray());
    }

    private static byte[] derUtcTime(Date date) {
        SimpleDateFormat fmt = new SimpleDateFormat("yyMMddHHmmss'Z'", Locale.US);
        fmt.setTimeZone(TimeZone.getTimeZone("UTC"));
        return derTag(0x17, fmt.format(date).getBytes(StandardCharsets.US_ASCII));
    }

    private static byte[] derGenTime(Date date) {
        SimpleDateFormat fmt = new SimpleDateFormat("yyyyMMddHHmmss'Z'", Locale.US);
        fmt.setTimeZone(TimeZone.getTimeZone("UTC"));
        return derTag(0x18, fmt.format(date).getBytes(StandardCharsets.US_ASCII));
    }

    private static byte[] readAll(File f) throws IOException {
        try (FileInputStream in = new FileInputStream(f)) {
            ByteArrayOutputStream out = new ByteArrayOutputStream((int) f.length());
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) {
                out.write(buf, 0, n);
            }
            return out.toByteArray();
        }
    }

    private static void writeAll(File f, byte[] data) throws IOException {
        try (FileOutputStream out = new FileOutputStream(f)) {
            out.write(data);
        }
    }
}
