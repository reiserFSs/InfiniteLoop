package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.BufferUnderflowException;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * BSON for the few things the launcher asks MongoDB. Documents are {@code LinkedHashMap<String, Object>}, arrays are
 * {@code ArrayList<Object>}; numbers are Integer, Long or Double. Types the launcher never inspects (ObjectId, dates,
 * binary, decimals, timestamps) come back as {@link Raw} and are written back byte for byte.
 */
final class Bson {
    private Bson() { }

    /** A value kept as its raw bytes so that a document read and written back stays identical. */
    static final class Raw {
        final int type;
        final byte[] bytes;

        Raw(int type, byte[] bytes) {
            this.type = type;
            this.bytes = bytes;
        }
    }

    /** A document from alternating names and values. */
    static Map<String, Object> doc(Object... pairs) {
        Map<String, Object> out = new LinkedHashMap<>();
        for (int index = 0; index < pairs.length; index += 2) out.put((String) pairs[index], pairs[index + 1]);
        return out;
    }

    static List<Object> list(Object... items) {
        List<Object> out = new ArrayList<>();
        for (Object item : items) out.add(item);
        return out;
    }

    static byte[] encode(Map<String, Object> document) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        writeDocument(out, document);
        return out.toByteArray();
    }

    @SuppressWarnings("unchecked")
    private static void writeDocument(ByteArrayOutputStream out, Map<String, Object> document) {
        ByteArrayOutputStream body = new ByteArrayOutputStream();
        for (Map.Entry<String, Object> entry : document.entrySet()) writeElement(body, entry.getKey(), entry.getValue());
        writeInt(out, body.size() + 5);
        out.write(body.toByteArray(), 0, body.size());
        out.write(0);
    }

    @SuppressWarnings("unchecked")
    private static void writeElement(ByteArrayOutputStream out, String name, Object value) {
        if (value instanceof Raw) {
            Raw raw = (Raw) value;
            out.write(raw.type);
            writeCString(out, name);
            out.write(raw.bytes, 0, raw.bytes.length);
        } else if (value == null) {
            out.write(0x0A);
            writeCString(out, name);
        } else if (value instanceof String) {
            out.write(0x02);
            writeCString(out, name);
            byte[] text = ((String) value).getBytes(StandardCharsets.UTF_8);
            writeInt(out, text.length + 1);
            out.write(text, 0, text.length);
            out.write(0);
        } else if (value instanceof Map) {
            out.write(0x03);
            writeCString(out, name);
            writeDocument(out, (Map<String, Object>) value);
        } else if (value instanceof List) {
            out.write(0x04);
            writeCString(out, name);
            Map<String, Object> indexed = new LinkedHashMap<>();
            List<Object> items = (List<Object>) value;
            for (int index = 0; index < items.size(); index++) indexed.put(Integer.toString(index), items.get(index));
            writeDocument(out, indexed);
        } else if (value instanceof Boolean) {
            out.write(0x08);
            writeCString(out, name);
            out.write((Boolean) value ? 1 : 0);
        } else if (value instanceof Integer) {
            out.write(0x10);
            writeCString(out, name);
            writeInt(out, (Integer) value);
        } else if (value instanceof Long) {
            out.write(0x12);
            writeCString(out, name);
            writeLong(out, (Long) value);
        } else if (value instanceof Double) {
            out.write(0x01);
            writeCString(out, name);
            writeLong(out, Double.doubleToRawLongBits((Double) value));
        } else {
            throw new IllegalArgumentException("Cannot encode " + value.getClass().getName());
        }
    }

    private static void writeCString(ByteArrayOutputStream out, String text) {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        out.write(bytes, 0, bytes.length);
        out.write(0);
    }

    private static void writeInt(ByteArrayOutputStream out, int value) {
        out.write(value);
        out.write(value >> 8);
        out.write(value >> 16);
        out.write(value >> 24);
    }

    private static void writeLong(ByteArrayOutputStream out, long value) {
        writeInt(out, (int) value);
        writeInt(out, (int) (value >> 32));
    }

    /** Reads one document from the start of {@code data}. */
    static Map<String, Object> decode(byte[] data) throws IOException {
        ByteBuffer buffer = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        return decode(buffer);
    }

    static Map<String, Object> decode(ByteBuffer buffer) throws IOException {
        try {
            return readDocument(buffer.order(ByteOrder.LITTLE_ENDIAN), 0);
        } catch (BufferUnderflowException error) {
            throw new IOException("Truncated BSON value", error);
        }
    }

    private static Map<String, Object> readDocument(ByteBuffer buffer, int depth) throws IOException {
        if (depth > 100) throw new IOException("BSON nesting is too deep");
        if (buffer.remaining() < 5) throw new IOException("Truncated BSON document");
        int length = buffer.getInt();
        if (length < 5 || length - 4 > buffer.remaining()) throw new IOException("Bad BSON length " + length);
        int end = buffer.position() + length - 4;
        if (buffer.get(end - 1) != 0) throw new IOException("Unterminated BSON document");
        ByteBuffer content = buffer.slice().order(ByteOrder.LITTLE_ENDIAN);
        content.limit(length - 5);
        Map<String, Object> out = new LinkedHashMap<>();
        while (content.hasRemaining()) {
            int type = content.get() & 0xFF;
            String name = readCString(content);
            out.put(name, readValue(content, type, depth));
        }
        buffer.position(end);
        return out;
    }

    private static Object readValue(ByteBuffer buffer, int type, int depth) throws IOException {
        switch (type) {
            case 0x01: return buffer.getDouble();
            case 0x02: {
                int length = buffer.getInt();
                if (length < 1 || length > buffer.remaining()) throw new IOException("Bad BSON string length");
                byte[] text = new byte[length - 1];
                buffer.get(text);
                if (buffer.get() != 0) throw new IOException("Unterminated BSON string");
                return new String(text, StandardCharsets.UTF_8);
            }
            case 0x03: return readDocument(buffer, depth + 1);
            case 0x04: {
                Map<String, Object> indexed = readDocument(buffer, depth + 1);
                return new ArrayList<>(indexed.values());
            }
            case 0x05: {
                int length = buffer.getInt();
                if (length < 0 || length > buffer.remaining() - 1 || length > Integer.MAX_VALUE - 5)
                    throw new IOException("Bad BSON binary length");
                byte[] raw = new byte[4 + 1 + length];
                ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN).putInt(length);
                buffer.get(raw, 4, 1 + length);
                return new Raw(type, raw);
            }
            case 0x06: case 0xFF: case 0x7F: return new Raw(type, new byte[0]);
            case 0x07: return raw(buffer, type, 12);
            case 0x08: {
                byte value = buffer.get();
                if (value != 0 && value != 1) throw new IOException("Invalid BSON boolean");
                return value == 1;
            }
            case 0x09: case 0x11: return raw(buffer, type, 8);
            case 0x0A: return null;
            case 0x10: return buffer.getInt();
            case 0x12: return buffer.getLong();
            case 0x13: return raw(buffer, type, 16);
            default: throw new IOException("Unsupported BSON type 0x" + Integer.toHexString(type));
        }
    }

    private static Raw raw(ByteBuffer buffer, int type, int length) throws IOException {
        if (length > buffer.remaining()) throw new IOException("Truncated BSON value");
        byte[] bytes = new byte[length];
        buffer.get(bytes);
        return new Raw(type, bytes);
    }

    private static String readCString(ByteBuffer buffer) throws IOException {
        int begin = buffer.position();
        while (buffer.hasRemaining()) {
            if (buffer.get() == 0) {
                int end = buffer.position();
                byte[] name = new byte[end - begin - 1];
                buffer.position(begin);
                buffer.get(name);
                buffer.position(end);
                return new String(name, StandardCharsets.UTF_8);
            }
        }
        throw new IOException("Unterminated BSON name");
    }

    /** The value as a long when it is an Integer or Long. */
    static Long asLong(Object value) {
        if (value instanceof Integer) return ((Integer) value).longValue();
        if (value instanceof Long) return (Long) value;
        return null;
    }
}
