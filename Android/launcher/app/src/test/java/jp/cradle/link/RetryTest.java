package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assert.fail;

import java.io.EOFException;
import java.io.IOException;
import java.net.ConnectException;
import java.net.SocketException;
import java.net.SocketTimeoutException;
import java.net.UnknownHostException;
import java.util.concurrent.atomic.AtomicInteger;
import org.junit.Test;

public class RetryTest {
    @Test
    public void aDroppedConnectionIsTransientButAnAbsentNetworkOrAnAnswerIsNot() {
        assertTrue(Retry.transientFailure(new SocketTimeoutException()));
        assertTrue(Retry.transientFailure(new SocketException("Connection reset")));
        assertTrue(Retry.transientFailure(new EOFException()));
        assertTrue(Retry.transientFailure(new Retry.HttpStatus(503)));
        assertFalse(Retry.transientFailure(new ConnectException()));
        assertFalse(Retry.transientFailure(new UnknownHostException()));
        assertFalse(Retry.transientFailure(new Retry.HttpStatus(404)));
        assertFalse(Retry.transientFailure(new Retry.HttpStatus(403)));
        assertFalse(Retry.transientFailure(new IOException("Checksum mismatch")));
    }

    @Test
    public void aTransientFailureIsTriedAgainAndThenSucceeds() throws IOException {
        AtomicInteger calls = new AtomicInteger();
        String result = Retry.run(3, 0, () -> {
            if (calls.incrementAndGet() < 3) throw new SocketTimeoutException("slow");
            return "ok";
        });
        assertEquals("ok", result);
        assertEquals(3, calls.get());
    }

    @Test
    public void theLastTransientFailureIsReportedAfterTheLimit() {
        AtomicInteger calls = new AtomicInteger();
        try {
            Retry.run(3, 0, () -> {
                calls.incrementAndGet();
                throw new SocketException("Connection reset");
            });
            fail();
        } catch (IOException expected) {
            assertEquals("Connection reset", expected.getMessage());
        }
        assertEquals(3, calls.get());
    }

    @Test
    public void aFailureThatCannotChangeIsNotRepeated() {
        AtomicInteger calls = new AtomicInteger();
        try {
            Retry.run(3, 0, () -> {
                calls.incrementAndGet();
                throw new Retry.HttpStatus(404);
            });
            fail();
        } catch (IOException expected) {
            assertEquals("HTTP 404", expected.getMessage());
        }
        assertEquals(1, calls.get());
    }
}
