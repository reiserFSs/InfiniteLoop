package jp.cradle.link;

import java.io.EOFException;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.net.ConnectException;
import java.net.NoRouteToHostException;
import java.net.ProtocolException;
import java.net.SocketException;
import java.net.SocketTimeoutException;
import javax.net.ssl.SSLException;
import javax.net.ssl.SSLHandshakeException;
import javax.net.ssl.SSLPeerUnverifiedException;

/** A few bounded retries for what a flaky connection causes; anything else (a 404, a bad checksum, no network) fails at once. */
final class Retry {
    interface Attempt<T> {
        T run() throws IOException;
    }

    /** A response that is not 200 once the redirects are followed. */
    static final class HttpStatus extends IOException {
        final int code;

        HttpStatus(int code) {
            super("HTTP " + code);
            this.code = code;
        }
    }

    private Retry() { }

    static boolean transientFailure(IOException failure) {
        if (failure instanceof HttpStatus) return ((HttpStatus) failure).code >= 500;
        if (failure instanceof ConnectException || failure instanceof NoRouteToHostException) return false;
        if (failure instanceof SocketTimeoutException || failure instanceof SocketException || failure instanceof EOFException) return true;
        // Android's HTTP stack reports a body cut short by a dropped connection as "unexpected end of stream", and a TLS
        // connection reset mid-download as an SSLException; both are the same flaky network, so the download resumes.
        if (failure instanceof ProtocolException) return failure.getMessage() != null && failure.getMessage().contains("unexpected end of stream");
        return failure instanceof SSLException && !(failure instanceof SSLHandshakeException) && !(failure instanceof SSLPeerUnverifiedException);
    }

    /** Runs {@code attempt} up to {@code attempts} times, waiting {@code delayMillis} times the attempt number between tries. */
    static <T> T run(int attempts, long delayMillis, Attempt<T> attempt) throws IOException {
        return run(attempts, delayMillis, "operation", attempt);
    }

    /** As {@link #run(int, long, Attempt)}; {@code label} names the operation in the launcher log (an address without its query). */
    static <T> T run(int attempts, long delayMillis, String label, Attempt<T> attempt) throws IOException {
        return run(attempts, delayMillis, false, label, attempt);
    }

    /**
     * The wait before attempt {@code number + 1}: {@code delayMillis} times the attempt number, or with {@code doubling}
     * {@code delayMillis} doubled after each attempt (2, 4, 8 s for 2 s), which outlasts a longer drop of the connection.
     */
    static long waitBefore(long delayMillis, int number, boolean doubling) {
        return doubling ? delayMillis << Math.min(Math.max(number - 1, 0), 16) : delayMillis * number;
    }

    /** As {@link #run(int, long, String, Attempt)}; {@code doubling} picks the wait of {@link #waitBefore}. */
    static <T> T run(int attempts, long delayMillis, boolean doubling, String label, Attempt<T> attempt) throws IOException {
        long started = LogDetail.now();
        for (int number = 1; ; number++) {
            try {
                T result = attempt.run();
                if (number > 1) {
                    LogDetail.event("net", "retry: " + label + " succeeded on attempt " + number + "/" + attempts
                        + " after " + (LogDetail.now() - started) + " ms");
                }
                return result;
            } catch (IOException failure) {
                boolean transientFailure = transientFailure(failure);
                if (number >= attempts || !transientFailure) {
                    LogDetail.event("net", "retry: " + label + " failed on attempt " + number + "/" + attempts
                        + (transientFailure ? " (no attempts left)" : " (not transient, no retry)") + " after "
                        + (LogDetail.now() - started) + " ms: " + LogDetail.brief(failure));
                    throw failure;
                }
                LogDetail.event("net", "retry: " + label + " attempt " + number + "/" + attempts + " failed (transient): "
                    + LogDetail.brief(failure) + "; next attempt in " + waitBefore(delayMillis, number, doubling) + " ms");
            }
            try {
                Thread.sleep(waitBefore(delayMillis, number, doubling));
            } catch (InterruptedException interrupted) {
                Thread.currentThread().interrupt();
                LogDetail.event("net", "retry: " + label + " interrupted while waiting for attempt " + (number + 1));
                throw new InterruptedIOException("Interrupted");
            }
        }
    }
}
