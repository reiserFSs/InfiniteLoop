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
    public void aBodyCutShortOrATlsResetMidDownloadIsTransientButABadCertificateIsNot() {
        assertTrue(Retry.transientFailure(new java.net.ProtocolException("unexpected end of stream on https://github.com/...")));
        assertTrue(Retry.transientFailure(new javax.net.ssl.SSLException("Read error: ssl=0x7b: I/O error during system call, Connection reset by peer")));
        assertFalse(Retry.transientFailure(new java.net.ProtocolException("Too many follow-up requests: 21")));
        assertFalse(Retry.transientFailure(new javax.net.ssl.SSLHandshakeException("Chain validation failed")));
        assertFalse(Retry.transientFailure(new javax.net.ssl.SSLPeerUnverifiedException("Hostname not verified")));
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
    public void downloadsWaitLongerAfterEachDropSoAShortOutageIsOutlasted() {
        assertEquals(2_000, Retry.waitBefore(2_000, 1, true));
        assertEquals(4_000, Retry.waitBefore(2_000, 2, true));
        assertEquals(8_000, Retry.waitBefore(2_000, 3, true));
        assertEquals(1_500, Retry.waitBefore(1_500, 1, false));
        assertEquals(3_000, Retry.waitBefore(1_500, 2, false));
    }

    @Test
    public void aDoublingRetryStillStopsAtItsLimit() {
        AtomicInteger calls = new AtomicInteger();
        try {
            Retry.run(4, 0, true, "test", () -> {
                calls.incrementAndGet();
                throw new SocketTimeoutException("slow");
            });
            fail();
        } catch (IOException expected) {
            assertEquals("slow", expected.getMessage());
        }
        assertEquals(4, calls.get());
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
