package jp.cradle.link;

import java.io.File;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.channels.FileChannel;
import java.nio.charset.StandardCharsets;
import java.nio.file.StandardOpenOption;
import java.util.ArrayList;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.function.Function;
import java.util.zip.CRC32;
import java.util.zip.DataFormatException;
import java.util.zip.Deflater;
import java.util.zip.Inflater;

/**
 * Rewrites a zip by copying each entry's compressed bytes as they are, so a large game APK is not inflated and
 * deflated again just to change one or two small entries. Only plain zips are handled (no zip64, encryption or
 * methods other than stored/deflated): for anything else {@link #rewrite} returns false and writes nothing useful,
 * and the caller uses its slower stream rewrite. The source must already be verified (the APK signature covers
 * every byte copied here), since raw copies are not re-checked against their CRC.
 */
final class ZipCopy {
    /** One entry to write: {@code content == null} copies the source entry's data under {@code name}. */
    record Out(String name, byte[] content, boolean stored) { }

    private static final int LOCAL = 0x04034b50, CENTRAL = 0x02014b50, END = 0x06054b50, ZIP64_LOCATOR = 0x07064b50;
    private static final long MAX = 0xFFFFFFFFL;

    private ZipCopy() { }

    private record Entry(String name, int flags, int method, int time, int date, long crc, long compressed,
                         long size, long offset) { }

    private record Written(String name, int method, int time, int date, long crc, long compressed, long size,
                           long offset) { }

    private static final class Unsupported extends IOException {
        Unsupported(String message) { super(message); }
    }

    /** Writes {@code target} with {@code edit}'s entries for each source entry, in order; false if unsupported. */
    static boolean rewrite(File source, File target, Function<String, List<Out>> edit) throws IOException {
        try (FileChannel in = FileChannel.open(source.toPath(), StandardOpenOption.READ)) {
            List<Entry> entries;
            try {
                entries = entries(in);
            } catch (Unsupported unsupported) {
                return false;
            }
            try (FileChannel out = FileChannel.open(target.toPath(), StandardOpenOption.WRITE,
                    StandardOpenOption.CREATE, StandardOpenOption.TRUNCATE_EXISTING)) {
                out.truncate(0);
                List<Written> written = new ArrayList<>();
                Set<String> names = new HashSet<>();
                for (Entry entry : entries) {
                    if (Thread.currentThread().isInterrupted()) throw new InterruptedIOException();
                    for (Out item : edit.apply(entry.name())) {
                        if (!names.add(item.name())) throw new IOException("Duplicate zip entry: " + item.name());
                        written.add(item.content() == null ? copy(in, out, entry, item) : add(out, entry, item));
                    }
                }
                finish(out, written);
            } catch (Unsupported unsupported) {
                return false;
            }
        }
        return true;
    }

    private static List<Entry> entries(FileChannel in) throws IOException {
        long length = in.size();
        int tail = (int) Math.min(length, 0xFFFF + 22);
        ByteBuffer end = read(in, length - tail, tail);
        int at = -1;
        for (int i = tail - 22; i >= 0; i--) {
            if (end.getInt(i) == END) { at = i; break; }
        }
        if (at < 0) throw new IOException("Not a zip archive");
        if (at >= 20 && end.getInt(at - 20) == ZIP64_LOCATOR) throw new Unsupported("zip64");
        int count = u16(end, at + 10);
        long cdSize = u32(end, at + 12), cdOffset = u32(end, at + 16);
        if (u16(end, at + 4) != 0 || u16(end, at + 6) != 0 || count != u16(end, at + 8) || count == 0xFFFF
                || cdSize == MAX || cdOffset == MAX) throw new Unsupported("zip64 or multi-disk");
        if (cdOffset + cdSize > length - tail + at) throw new IOException("Invalid zip central directory");
        ByteBuffer cd = read(in, cdOffset, (int) cdSize);
        List<Entry> entries = new ArrayList<>(count);
        int p = 0;
        for (int i = 0; i < count; i++) {
            if (p + 46 > cd.limit() || cd.getInt(p) != CENTRAL) throw new IOException("Invalid zip central directory");
            int flags = u16(cd, p + 8), method = u16(cd, p + 10);
            long compressed = u32(cd, p + 20), size = u32(cd, p + 24), offset = u32(cd, p + 42);
            int nameLength = u16(cd, p + 28), extra = u16(cd, p + 30), comment = u16(cd, p + 32);
            if ((flags & 1) != 0 || (method != 0 && method != 8)) throw new Unsupported("encrypted or unusual method");
            if (compressed == MAX || size == MAX || offset == MAX) throw new Unsupported("zip64 entry");
            if (p + 46 + nameLength > cd.limit()) throw new IOException("Invalid zip central directory");
            byte[] name = new byte[nameLength];
            for (int k = 0; k < nameLength; k++) name[k] = cd.get(p + 46 + k);
            entries.add(new Entry(new String(name, StandardCharsets.UTF_8), flags, method, u16(cd, p + 12),
                u16(cd, p + 14), u32(cd, p + 16), compressed, size, offset));
            p += 46 + nameLength + extra + comment;
        }
        return entries;
    }

    private static Written copy(FileChannel in, FileChannel out, Entry entry, Out item) throws IOException {
        ByteBuffer local = read(in, entry.offset(), 30);
        if (local.getInt(0) != LOCAL) throw new IOException("Invalid zip local header: " + entry.name());
        long data = entry.offset() + 30 + u16(local, 26) + u16(local, 28);
        if (data + entry.compressed() > in.size()) throw new IOException("Truncated zip entry: " + entry.name());
        if (item.stored() && entry.method() == 8) {
            return inflateStored(in, out, entry, item.name(), data);
        }
        long offset = out.position();
        header(out, item.name(), entry.method(), entry.time(), entry.date(), entry.crc(), entry.compressed(), entry.size());
        for (long done = 0; done < entry.compressed(); ) {
            long moved = in.transferTo(data + done, entry.compressed() - done, out);
            if (moved <= 0) throw new IOException("Could not copy zip entry: " + entry.name());
            done += moved;
        }
        return written(item.name(), entry.method(), entry.time(), entry.date(), entry.crc(), entry.compressed(),
            entry.size(), offset);
    }

    private static Written inflateStored(FileChannel in, FileChannel out, Entry entry, String name, long data)
            throws IOException {
        long offset = out.position();
        header(out, name, 0, entry.time(), entry.date(), entry.crc(), entry.size(), entry.size());
        Inflater inflater = new Inflater(true);
        CRC32 crc = new CRC32();
        long produced = 0;
        try {
            ByteBuffer input = ByteBuffer.allocate(64 * 1024);
            byte[] output = new byte[64 * 1024];
            long read = 0;
            boolean padded = false;
            while (!inflater.finished()) {
                if (inflater.needsInput()) {
                    if (read >= entry.compressed()) {
                        // zlib may want one extra byte past a raw deflate stream (as java.util.zip feeds it).
                        if (padded) throw new IOException("Truncated deflated entry: " + entry.name());
                        padded = true;
                        inflater.setInput(new byte[1]);
                        continue;
                    }
                    input.clear();
                    input.limit((int) Math.min(input.capacity(), entry.compressed() - read));
                    int got = in.read(input, data + read);
                    if (got <= 0) throw new IOException("Truncated deflated entry: " + entry.name());
                    read += got;
                    inflater.setInput(input.array(), 0, got);
                }
                int count = inflater.inflate(output);
                if (count > 0) {
                    produced += count;
                    if (produced > entry.size()) throw new IOException("Deflated entry is larger than stated");
                    crc.update(output, 0, count);
                    writeFully(out, ByteBuffer.wrap(output, 0, count));
                } else if (inflater.needsDictionary()) {
                    throw new IOException("Unsupported deflated entry: " + entry.name());
                }
            }
        } catch (DataFormatException invalid) {
            throw new IOException("Invalid deflated entry: " + entry.name(), invalid);
        } finally {
            inflater.end();
        }
        if (produced != entry.size() || crc.getValue() != entry.crc()) {
            throw new IOException("Deflated entry does not match its checksum: " + entry.name());
        }
        return written(name, 0, entry.time(), entry.date(), entry.crc(), entry.size(), entry.size(), offset);
    }

    private static Written add(FileChannel out, Entry entry, Out item) throws IOException {
        byte[] content = item.content();
        CRC32 crc = new CRC32();
        crc.update(content);
        byte[] body = content;
        int method = 0;
        if (!item.stored()) {
            Deflater deflater = new Deflater(Deflater.DEFAULT_COMPRESSION, true);
            try {
                deflater.setInput(content);
                deflater.finish();
                java.io.ByteArrayOutputStream packed = new java.io.ByteArrayOutputStream(content.length / 2 + 64);
                byte[] buffer = new byte[8192];
                while (!deflater.finished()) packed.write(buffer, 0, deflater.deflate(buffer));
                body = packed.toByteArray();
                method = 8;
            } finally {
                deflater.end();
            }
        }
        long offset = out.position();
        header(out, item.name(), method, entry.time(), entry.date(), crc.getValue(), body.length, content.length);
        writeFully(out, ByteBuffer.wrap(body));
        return written(item.name(), method, entry.time(), entry.date(), crc.getValue(), body.length, content.length,
            offset);
    }

    private static Written written(String name, int method, int time, int date, long crc, long compressed, long size,
                                   long offset) throws Unsupported {
        if (compressed >= MAX || size >= MAX || offset >= MAX) throw new Unsupported("zip64 output");
        return new Written(name, method, time, date, crc, compressed, size, offset);
    }

    private static void header(FileChannel out, String name, int method, int time, int date, long crc,
                               long compressed, long size) throws IOException {
        byte[] bytes = name.getBytes(StandardCharsets.UTF_8);
        ByteBuffer header = ByteBuffer.allocate(30 + bytes.length).order(ByteOrder.LITTLE_ENDIAN);
        header.putInt(LOCAL).putShort((short) 20).putShort((short) 0x0800).putShort((short) method)
            .putShort((short) time).putShort((short) date).putInt((int) crc).putInt((int) compressed)
            .putInt((int) size).putShort((short) bytes.length).putShort((short) 0).put(bytes);
        header.flip();
        writeFully(out, header);
    }

    private static void finish(FileChannel out, List<Written> entries) throws IOException {
        if (entries.size() >= 0xFFFF) throw new Unsupported("too many entries");
        long start = out.position();
        for (Written entry : entries) {
            byte[] bytes = entry.name().getBytes(StandardCharsets.UTF_8);
            ByteBuffer record = ByteBuffer.allocate(46 + bytes.length).order(ByteOrder.LITTLE_ENDIAN);
            record.putInt(CENTRAL).putShort((short) 20).putShort((short) 20).putShort((short) 0x0800)
                .putShort((short) entry.method()).putShort((short) entry.time()).putShort((short) entry.date())
                .putInt((int) entry.crc()).putInt((int) entry.compressed()).putInt((int) entry.size())
                .putShort((short) bytes.length).putShort((short) 0).putShort((short) 0).putShort((short) 0)
                .putShort((short) 0).putInt(0).putInt((int) entry.offset()).put(bytes);
            record.flip();
            writeFully(out, record);
        }
        long size = out.position() - start;
        if (start >= MAX || size >= MAX) throw new Unsupported("zip64 output");
        ByteBuffer end = ByteBuffer.allocate(22).order(ByteOrder.LITTLE_ENDIAN);
        end.putInt(END).putShort((short) 0).putShort((short) 0).putShort((short) entries.size())
            .putShort((short) entries.size()).putInt((int) size).putInt((int) start).putShort((short) 0);
        end.flip();
        writeFully(out, end);
    }

    private static ByteBuffer read(FileChannel in, long position, int length) throws IOException {
        if (position < 0) throw new IOException("Invalid zip archive");
        ByteBuffer buffer = ByteBuffer.allocate(length).order(ByteOrder.LITTLE_ENDIAN);
        while (buffer.hasRemaining()) {
            if (in.read(buffer, position + buffer.position()) < 0) throw new IOException("Truncated zip archive");
        }
        buffer.flip();
        return buffer;
    }

    private static void writeFully(FileChannel out, ByteBuffer buffer) throws IOException {
        while (buffer.hasRemaining()) out.write(buffer);
    }

    private static int u16(ByteBuffer buffer, int at) {
        return buffer.getShort(at) & 0xFFFF;
    }

    private static long u32(ByteBuffer buffer, int at) {
        return buffer.getInt(at) & MAX;
    }
}
