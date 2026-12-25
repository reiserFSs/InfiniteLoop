package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.ByteArrayOutputStream;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.io.OutputStream;
import java.util.ArrayList;
import java.util.List;

import org.junit.Test;

public class ExportTargetTest {
    /** Records the modes asked for; refuses the first {@code refusals} with {@code refusal}. */
    private static final class FakeProvider implements ExportTarget.Opener {
        final List<String> modes = new ArrayList<>();
        final OutputStream stream = new ByteArrayOutputStream();
        final RuntimeException runtimeRefusal;
        final IOException ioRefusal;
        int refusals;

        FakeProvider(RuntimeException runtimeRefusal, IOException ioRefusal, int refusals) {
            this.runtimeRefusal = runtimeRefusal;
            this.ioRefusal = ioRefusal;
            this.refusals = refusals;
        }

        @Override
        public OutputStream open(String mode) throws IOException {
            modes.add(mode);
            if (refusals-- > 0) {
                if (runtimeRefusal != null) throw runtimeRefusal;
                throw ioRefusal;
            }
            return stream;
        }
    }

    @Test
    public void anOverwrittenFileIsCutOffAtTheNewEnd() throws IOException {
        // "w" alone keeps an older, longer save's tail after the new archive, and the file no longer opens.
        FakeProvider provider = new FakeProvider(null, null, 0);
        assertSame(provider.stream, ExportTarget.open(provider));
        assertEquals(List.of("wt"), provider.modes);
    }

    @Test
    public void aProviderThatOnlyKnowsWStillGetsTheSave() throws IOException {
        Object[][] refusals = {
            {new IllegalArgumentException("Unsupported mode: wt"), null},
            {new UnsupportedOperationException("wt"), null},
            {null, new FileNotFoundException("Unsupported mode: wt")},
        };
        for (Object[] refusal : refusals) {
            FakeProvider provider = new FakeProvider((RuntimeException) refusal[0], (IOException) refusal[1], 1);
            assertSame(provider.stream, ExportTarget.open(provider));
            assertEquals(List.of("wt", "w"), provider.modes);
        }
    }

    @Test
    public void noPermissionIsNotRetried() throws IOException {
        FakeProvider provider = new FakeProvider(new SecurityException("no grant"), null, 2);
        try {
            ExportTarget.open(provider);
            fail("a missing permission is the answer, not a mode problem");
        } catch (SecurityException expected) {
            assertEquals(List.of("wt"), provider.modes);
        }
    }

    @Test
    public void aRefusalOfBothModesReachesTheCaller() {
        FakeProvider provider = new FakeProvider(new IllegalArgumentException("read-only"), null, 2);
        try {
            ExportTarget.open(provider);
            fail("expected the second refusal");
        } catch (IllegalArgumentException | IOException expected) {
            assertEquals(List.of("wt", "w"), provider.modes);
        }
    }

    @Test
    public void aProviderWithNoStreamGivesNull() throws IOException {
        assertNull(ExportTarget.open(mode -> null));
    }

    @Test
    public void aSaveThatFailedBeforeWritingKeepsThePlayersEarlierFile() {
        // Picked "overwrite" on last week's save, then the game was still open or the server stopped: that save stays.
        assertFalse(ExportTarget.removeAfterFailure(false, 48_000_000L));
        // The provider did not say how big it is: it may be a save, so it stays too.
        assertFalse(ExportTarget.removeAfterFailure(false, -1));
        // The empty file the picker just made goes, so no empty "backup" is left behind.
        assertTrue(ExportTarget.removeAfterFailure(false, 0));
    }

    @Test
    public void aCutOffSaveIsRemoved() {
        assertTrue(ExportTarget.removeAfterFailure(true, -1));
        assertTrue(ExportTarget.removeAfterFailure(true, 0));
        assertTrue(ExportTarget.removeAfterFailure(true, 1234));
    }
}
