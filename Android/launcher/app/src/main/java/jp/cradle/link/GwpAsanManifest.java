package jp.cradle.link;

import java.io.IOException;

final class GwpAsanManifest {
    private static final int ALLOW_BACKUP = 0x01010280;
    private static final int GWP_ASAN = 0x01010616;
    private static final int DEBUGGABLE = 0x0101000f;
    private static final String OLD_NAME = "allowBackup";
    private static final String GWP_NAME = "gwpAsanMode";
    private static final String NEW_NAME = "debuggable";

    private GwpAsanManifest() { }

    static byte[] enable(byte[] original) throws IOException {
        byte[] xml = original.clone();
        if (u16(xml, 0) != 3 || u16(xml, 2) != 8 || u32(xml, 4) != xml.length) {
            throw invalid();
        }
        int pool = 8;
        if (u16(xml, pool) != 1 || u16(xml, pool + 2) != 28) throw invalid();
        int poolSize = u32(xml, pool + 4);
        int stringCount = u32(xml, pool + 8);
        int flags = u32(xml, pool + 16);
        int stringsStart = u32(xml, pool + 20);
        if (poolSize < 28 || pool + (long) poolSize > xml.length ||
            stringCount < 1 || stringCount > (poolSize - 28) / 4 ||
            (flags & 0x100) != 0 || stringsStart < 28 + stringCount * 4 ||
            stringsStart >= poolSize) throw invalid();
        // shortcut: this diagnostic build accepts the game's UTF-16 AXML only; revise if its encoding changes.
        int applicationName = findString(xml, pool, poolSize, stringCount, stringsStart, "application");
        int backupName = findString(xml, pool, poolSize, stringCount, stringsStart, OLD_NAME);
        int gwpName = findString(xml, pool, poolSize, stringCount, stringsStart, GWP_NAME);
        int debugName = findString(xml, pool, poolSize, stringCount, stringsStart, NEW_NAME);
        int states = (backupName >= 0 ? 1 : 0) + (gwpName >= 0 ? 1 : 0) + (debugName >= 0 ? 1 : 0);
        if (applicationName < 0 || states != 1) throw invalid();
        boolean enabled = debugName >= 0;
        int targetName = enabled ? debugName : gwpName >= 0 ? gwpName : backupName;
        int sourceId = enabled ? DEBUGGABLE : gwpName >= 0 ? GWP_ASAN : ALLOW_BACKUP;

        int map = pool + poolSize;
        if (u16(xml, map) != 0x180 || u16(xml, map + 2) != 8) throw invalid();
        int mapSize = u32(xml, map + 4);
        if (mapSize < 8 || map % 4 != 0 || (mapSize - 8) % 4 != 0 ||
            map + (long) mapSize > xml.length) throw invalid();
        int idCount = (mapSize - 8) / 4;
        if (targetName >= idCount || u32(xml, map + 8 + targetName * 4) != sourceId) throw invalid();

        int appCount = 0;
        int attrStart = -1;
        int attrCount = 0;
        int attrIndex = -1;
        int target = -1;
        for (int chunk = map + mapSize; chunk < xml.length; ) {
            int type = u16(xml, chunk);
            int headerSize = u16(xml, chunk + 2);
            int size = u32(xml, chunk + 4);
            if (headerSize < 8 || size < headerSize || chunk + (long) size > xml.length) throw invalid();
            if (type == 0x102) {
                if (size < 36) throw invalid();
                int elementName = u32(xml, chunk + 20);
                int start = u16(xml, chunk + 24);
                int stride = u16(xml, chunk + 26);
                int count = u16(xml, chunk + 28);
                long first = chunk + 16L + start;
                if (start < 20 || stride < 20 || first + (long) stride * count > chunk + (long) size) {
                    throw invalid();
                }
                if (elementName == applicationName) {
                    appCount++;
                    if (appCount != 1 || stride != 20 || count == 0 ||
                        u16(xml, chunk + 30) != 0 || u16(xml, chunk + 32) != 0 ||
                        u16(xml, chunk + 34) != 0) throw invalid();
                    attrStart = (int) first;
                    attrCount = count;
                }
                int lastId = 0;
                for (int index = 0; index < count; index++) {
                    int item = (int) first + index * stride;
                    int name = u32(xml, item + 4);
                    if (name == targetName) {
                        if (elementName != applicationName || target != -1) throw invalid();
                        target = item;
                        attrIndex = index;
                    }
                    if (elementName == applicationName) {
                        if (name < 0 || name >= idCount) throw invalid();
                        int id = u32(xml, map + 8 + name * 4);
                        if (id < lastId || ((id == GWP_ASAN || id == DEBUGGABLE) && name != targetName)) throw invalid();
                        lastId = id;
                    }
                }
            }
            chunk += size;
        }
        if (appCount != 1 || target < 0 || u32(xml, target + 8) != -1 || u16(xml, target + 12) != 8) {
            throw invalid();
        }
        if (enabled) {
            if ((xml[target + 15] & 0xff) != 0x12 || (u32(xml, target + 16) != -1 && u32(xml, target + 16) != 0)) {
                throw invalid();
            }
            if (u32(xml, target + 16) == -1) return xml;
            put32(xml, target + 16, -1);
            return xml;
        }
        if ((xml[target + 15] & 0xff) != (gwpName >= 0 ? 0x10 : 0x12) ||
            u32(xml, target + 16) != (gwpName >= 0 ? 1 : -1)) throw invalid();

        int nameAt = stringPosition(xml, pool, poolSize, stringsStart, targetName);
        put16(xml, nameAt, NEW_NAME.length());
        for (int i = 0; i < NEW_NAME.length(); i++) {
            put16(xml, nameAt + 2 + 2 * i, NEW_NAME.charAt(i));
        }
        put16(xml, nameAt + 2 + 2 * NEW_NAME.length(), 0);
        put32(xml, map + 8 + targetName * 4, DEBUGGABLE);
        xml[target + 15] = 0x12;
        put32(xml, target + 16, -1);

        byte[] attribute = new byte[20];
        System.arraycopy(xml, target, attribute, 0, 20);
        int insertion = attrIndex;
        while (insertion > 0) {
            int previous = attrStart + (insertion - 1) * 20;
            int name = u32(xml, previous + 4);
            if (name < 0 || name >= idCount) throw invalid();
            if (u32(xml, map + 8 + name * 4) <= DEBUGGABLE) break;
            System.arraycopy(xml, previous, xml, attrStart + insertion * 20, 20);
            insertion--;
        }
        System.arraycopy(attribute, 0, xml, attrStart + insertion * 20, 20);
        return xml;
    }

    static byte[] disable(byte[] original) throws IOException {
        byte[] xml = original.clone();
        if (u16(xml, 0) != 3 || u16(xml, 2) != 8 || u32(xml, 4) != xml.length) {
            throw invalid();
        }
        int pool = 8;
        if (u16(xml, pool) != 1 || u16(xml, pool + 2) != 28) throw invalid();
        int poolSize = u32(xml, pool + 4);
        int stringCount = u32(xml, pool + 8);
        int flags = u32(xml, pool + 16);
        int stringsStart = u32(xml, pool + 20);
        if (poolSize < 28 || pool + (long) poolSize > xml.length ||
            stringCount < 1 || stringCount > (poolSize - 28) / 4 ||
            (flags & 0x100) != 0 || stringsStart < 28 + stringCount * 4 ||
            stringsStart >= poolSize) throw invalid();
        int applicationName = findString(xml, pool, poolSize, stringCount, stringsStart, "application");
        int backupName = findString(xml, pool, poolSize, stringCount, stringsStart, OLD_NAME);
        int gwpName = findString(xml, pool, poolSize, stringCount, stringsStart, GWP_NAME);
        int debugName = findString(xml, pool, poolSize, stringCount, stringsStart, NEW_NAME);
        int states = (backupName >= 0 ? 1 : 0) + (gwpName >= 0 ? 1 : 0) + (debugName >= 0 ? 1 : 0);
        if (applicationName < 0 || states != 1) throw invalid();
        if (debugName < 0) return xml; // still allowBackup/gwpAsanMode: nothing to disable
        int targetName = debugName;

        int map = pool + poolSize;
        if (u16(xml, map) != 0x180 || u16(xml, map + 2) != 8) throw invalid();
        int mapSize = u32(xml, map + 4);
        if (mapSize < 8 || map % 4 != 0 || (mapSize - 8) % 4 != 0 ||
            map + (long) mapSize > xml.length) throw invalid();
        int idCount = (mapSize - 8) / 4;
        if (targetName >= idCount || u32(xml, map + 8 + targetName * 4) != DEBUGGABLE) throw invalid();

        int appCount = 0;
        int target = -1;
        for (int chunk = map + mapSize; chunk < xml.length; ) {
            int type = u16(xml, chunk);
            int headerSize = u16(xml, chunk + 2);
            int size = u32(xml, chunk + 4);
            if (headerSize < 8 || size < headerSize || chunk + (long) size > xml.length) throw invalid();
            if (type == 0x102) {
                if (size < 36) throw invalid();
                int elementName = u32(xml, chunk + 20);
                int start = u16(xml, chunk + 24);
                int stride = u16(xml, chunk + 26);
                int count = u16(xml, chunk + 28);
                long first = chunk + 16L + start;
                if (start < 20 || stride < 20 || first + (long) stride * count > chunk + (long) size) {
                    throw invalid();
                }
                if (elementName == applicationName) {
                    appCount++;
                    if (appCount != 1 || stride != 20 || count == 0 ||
                        u16(xml, chunk + 30) != 0 || u16(xml, chunk + 32) != 0 ||
                        u16(xml, chunk + 34) != 0) throw invalid();
                }
                int lastId = 0;
                for (int index = 0; index < count; index++) {
                    int item = (int) first + index * stride;
                    int name = u32(xml, item + 4);
                    if (name == targetName) {
                        if (elementName != applicationName || target != -1) throw invalid();
                        target = item;
                    }
                    if (elementName == applicationName) {
                        if (name < 0 || name >= idCount) throw invalid();
                        int id = u32(xml, map + 8 + name * 4);
                        if (id < lastId || ((id == GWP_ASAN || id == DEBUGGABLE) && name != targetName)) throw invalid();
                        lastId = id;
                    }
                }
            }
            chunk += size;
        }
        if (appCount != 1 || target < 0 || u32(xml, target + 8) != -1 || u16(xml, target + 12) != 8
                || (xml[target + 15] & 0xff) != 0x12
                || (u32(xml, target + 16) != -1 && u32(xml, target + 16) != 0)) throw invalid();
        if (u32(xml, target + 16) == 0) return xml;
        put32(xml, target + 16, 0);
        return xml;
    }

    private static int findString(byte[] xml, int pool, int poolSize, int count, int start, String expected)
            throws IOException {
        int found = -1;
        for (int i = 0; i < count; i++) {
            int at = stringPosition(xml, pool, poolSize, start, i);
            if (u16(xml, at) != expected.length() || at + 2L + expected.length() * 2 + 2 > pool + (long) poolSize) {
                continue;
            }
            boolean equal = true;
            for (int j = 0; j < expected.length(); j++) {
                if (u16(xml, at + 2 + j * 2) != expected.charAt(j)) {
                    equal = false;
                    break;
                }
            }
            if (equal) {
                if (found != -1) throw invalid();
                found = i;
            }
        }
        return found;
    }

    private static int stringPosition(byte[] xml, int pool, int poolSize, int start, int index)
            throws IOException {
        int offset = u32(xml, pool + 28 + index * 4);
        long at = pool + (long) start + offset;
        if (offset < 0 || at < pool + 28L || at + 2 > pool + (long) poolSize) throw invalid();
        return (int) at;
    }

    private static int u16(byte[] data, int at) throws IOException {
        if (at < 0 || at > data.length - 2) throw invalid();
        return (data[at] & 0xff) | (data[at + 1] & 0xff) << 8;
    }

    private static int u32(byte[] data, int at) throws IOException {
        if (at < 0 || at > data.length - 4) throw invalid();
        return u16(data, at) | u16(data, at + 2) << 16;
    }

    private static void put16(byte[] data, int at, int value) {
        data[at] = (byte) value;
        data[at + 1] = (byte) (value >>> 8);
    }

    private static void put32(byte[] data, int at, int value) {
        put16(data, at, value);
        put16(data, at + 2, value >>> 16);
    }

    private static IOException invalid() {
        return new IOException("Unsupported diagnostic game manifest");
    }
}
