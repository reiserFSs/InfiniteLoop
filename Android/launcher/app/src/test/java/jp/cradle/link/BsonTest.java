package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.IOException;
import java.util.Arrays;
import java.util.List;
import java.util.Map;

import org.junit.Test;

public class BsonTest {
    @Test
    public void encodesAKnownDocumentExactly() {
        // {"hello": "world"} from the BSON specification.
        byte[] expected = {0x16, 0, 0, 0, 0x02, 'h', 'e', 'l', 'l', 'o', 0, 6, 0, 0, 0, 'w', 'o', 'r', 'l', 'd', 0, 0};
        assertArrayEquals(expected, Bson.encode(Bson.doc("hello", "world")));
    }

    @Test
    @SuppressWarnings("unchecked")
    public void everyKindOfValueSurvivesARoundTrip() throws IOException {
        Bson.Raw objectId = new Bson.Raw(0x07, new byte[] {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12});
        Bson.Raw binary = new Bson.Raw(0x05, new byte[] {2, 0, 0, 0, 4, 9, 8});
        Bson.Raw date = new Bson.Raw(0x09, new byte[] {1, 0, 0, 0, 0, 0, 0, 0});
        Bson.Raw decimal = new Bson.Raw(0x13, new byte[16]);
        Map<String, Object> source = Bson.doc("_id", objectId, "text", "日本語 ✓", "int", 7, "long", 10003234L, "double", 1.5,
            "yes", true, "no", false, "nothing", null, "binary", binary, "date", date, "decimal", decimal,
            "nested", Bson.doc("list", Bson.list(1, 2L, "three", Bson.doc("k", 5L, "v", Bson.list()))));
        byte[] bytes = Bson.encode(source);
        Map<String, Object> back = Bson.decode(bytes);
        assertEquals(Arrays.asList(source.keySet().toArray()), Arrays.asList(back.keySet().toArray()));
        assertArrayEquals(bytes, Bson.encode(back));
        assertEquals("日本語 ✓", back.get("text"));
        assertEquals(Integer.valueOf(7), back.get("int"));
        assertEquals(Long.valueOf(10003234L), back.get("long"));
        assertEquals(Boolean.FALSE, back.get("no"));
        assertNull(back.get("nothing"));
        assertTrue(back.containsKey("nothing"));
        List<Object> list = (List<Object>) ((Map<String, Object>) back.get("nested")).get("list");
        assertEquals(4, list.size());
        assertEquals(Long.valueOf(5L), ((Map<String, Object>) list.get(3)).get("k"));
    }

    @Test
    public void damagedInputIsRefusedInsteadOfMisread() {
        byte[] good = Bson.encode(Bson.doc("a", "b"));
        byte[] truncated = Arrays.copyOf(good, good.length - 3);
        byte[] wrongLength = good.clone();
        wrongLength[0] = (byte) (wrongLength[0] + 1);
        byte[] unknownType = good.clone();
        unknownType[4] = 0x0D;
        byte[] shortInt = {9, 0, 0, 0, 0x10, 'i', 0, 42, 0};
        byte[] unterminatedName = {7, 0, 0, 0, 0x0A, 'i', 0};
        byte[] overflowBinary = {12, 0, 0, 0, 0x05, 'b', 0, -1, -1, -1, 127, 0};
        byte[] badString = good.clone();
        badString[badString.length - 2] = 'x';
        byte[] overlongChild = {13, 0, 0, 0, 0x03, 'n', 0, 6, 0, 0, 0, 0, 0};
        for (byte[] bad : new byte[][] {truncated, wrongLength, unknownType, shortInt, unterminatedName, overflowBinary, badString, overlongChild}) {
            try {
                Bson.decode(bad);
                fail("Accepted damaged BSON");
            } catch (IOException expected) {
                // Refused.
            }
        }
    }

    @Test
    public void onlyIntegersCountAsLongs() {
        assertEquals(Long.valueOf(3), Bson.asLong(3));
        assertEquals(Long.valueOf(3), Bson.asLong(3L));
        assertNull(Bson.asLong("3"));
        assertNull(Bson.asLong(3.0));
    }
}
