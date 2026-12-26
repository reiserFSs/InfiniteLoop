package jp.cradle.link;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.util.Properties;

/**
 * Keeps a dropped APK download (the launcher's own update, Termux, Shizuku) for the next tap. Beside the partial file a
 * small note records where it came from and the server's validator (a strong ETag, else Last-Modified); the next attempt
 * asks for the rest with {@code Range} and {@code If-Range}, so a file changed on the server comes back whole instead of
 * being glued onto old bytes. The caller still compares the finished file's SHA-256 with the release's.
 */
final class DownloadResume {
    /** Longest validator kept; real ETags and HTTP dates are far shorter. */
    private static final int MAX_VALIDATOR = 200;
    private static final String SUFFIX = ".resume";

    /** A failure that makes the bytes on disk useless (the file is larger than allowed): the partial file goes. */
    static final class Unusable extends IOException {
        Unusable(String message) {
            super(message);
        }
    }

    /** What the note beside a partial file says. */
    static final class Saved {
        final String source;
        final String validator;
        /** The whole file's length, or -1 when the server did not say. */
        final long length;
        /** The transfer finished; only the release's checksum list was missing when the earlier try ended. */
        final boolean finished;

        Saved(String source, String validator, long length) {
            this(source, validator, length, false);
        }

        Saved(String source, String validator, long length, boolean finished) {
            this.source = source;
            this.validator = validator;
            this.length = length;
            this.finished = finished;
        }
    }

    /** Where the next attempt starts, and why (for the launcher log). */
    static final class Plan {
        final long from;
        final String validator;
        final String reason;
        /** The whole file is already on disk: it is hashed again and compared with the checksum list, without a transfer. */
        final boolean finished;

        private Plan(long from, String validator, String reason) {
            this(from, validator, reason, false);
        }

        private Plan(long from, String validator, String reason, boolean finished) {
            this.from = from;
            this.validator = validator;
            this.reason = reason;
            this.finished = finished;
        }
    }

    private DownloadResume() { }

    static File noteFile(File target) {
        return new File(target.getPath() + SUFFIX);
    }

    /**
     * The validator {@code If-Range} can use: a strong ETag, else Last-Modified, else null. A weak ETag
     * ({@code W/"..."}) never matches a range request, and a value with a line break or of odd length is not used.
     */
    static String validator(String etag, String lastModified) {
        if (usable(etag) && !etag.trim().startsWith("W/")) return etag.trim();
        if (usable(lastModified)) return lastModified.trim();
        return null;
    }

    private static boolean usable(String value) {
        if (value == null) return false;
        String text = value.trim();
        if (text.isEmpty() || text.length() > MAX_VALIDATOR) return false;
        for (int index = 0; index < text.length(); index++) {
            char c = text.charAt(index);
            if (c < 0x20 || c > 0x7e) return false;
        }
        return true;
    }

    /**
     * Whether {@code onDisk} bytes of an earlier attempt at {@code source} can be continued. Only a partial file of the same
     * address (the address names the release and asset, so a new version starts over), with a validator and shorter than
     * the whole file, is continued.
     */
    static Plan plan(Saved saved, String source, long onDisk) {
        if (onDisk <= 0) return new Plan(0, null, "no partial file");
        if (saved == null) return new Plan(0, null, "no resume note");
        if (source == null || !source.equals(saved.source)) return new Plan(0, null, "the partial file is of another release or asset");
        if (saved.finished) {
            if (saved.length > 0 && onDisk == saved.length) {
                return new Plan(onDisk, null, "the whole file (" + onDisk + " bytes) arrived in an earlier try; only its checksum is left", true);
            }
            return new Plan(0, null, "the finished file changed size (" + onDisk + " of " + saved.length + " bytes)");
        }
        if (saved.validator == null) return new Plan(0, null, "the server gave no ETag or Last-Modified");
        if (saved.length > 0 && onDisk >= saved.length) {
            return new Plan(0, null, "the partial file is not shorter than the whole file (" + onDisk + " of " + saved.length + " bytes)");
        }
        return new Plan(onDisk, saved.validator, "continuing at byte " + onDisk + (saved.length > 0 ? " of " + saved.length : ""));
    }

    /**
     * Whether a failed download keeps its partial file for the next tap: only while the transfer itself was cut off (no
     * network, a timeout, a cancel, a full disk). A finished transfer that then failed its checks, an address the server no
     * longer serves (4xx) and a file larger than allowed start over.
     */
    static boolean keepPartial(boolean transferFinished, Throwable failure) {
        if (transferFinished || !(failure instanceof IOException)) return false;
        if (failure instanceof Unusable) return false;
        if (failure instanceof Retry.HttpStatus) {
            int code = ((Retry.HttpStatus) failure).code;
            return code >= 500;
        }
        return true;
    }

    /**
     * Whether a whole file whose checks could not run keeps its bytes for the next tap: only when the transfer finished and
     * then the checksum list itself could not be fetched for a passing reason (the same ones {@link #keepPartial} keeps).
     * The next tap hashes the file again and compares it with the list before anything uses it.
     */
    static boolean keepFinished(boolean transferFinished, boolean checksumRead, Throwable checksumFailure) {
        return transferFinished && !checksumRead && keepPartial(false, checksumFailure);
    }

    /** The note beside {@code target}, or null when there is none or it cannot be read. */
    static Saved load(File target) {
        File note = noteFile(target);
        if (!note.isFile() || note.length() > 4096) return null;
        Properties values = new Properties();
        try (InputStream in = new FileInputStream(note)) {
            values.load(in);
        } catch (IOException | IllegalArgumentException unreadable) {
            return null;
        }
        String source = values.getProperty("source");
        if (source == null || source.isEmpty()) return null;
        String validator = values.getProperty("validator");
        long length;
        try {
            length = Long.parseLong(values.getProperty("length", "-1"));
        } catch (NumberFormatException malformed) {
            length = -1;
        }
        return new Saved(source, usable(validator) ? validator.trim() : null, length > 0 ? length : -1,
            "true".equals(values.getProperty("finished")));
    }

    /** Notes that {@code target} holds the whole of {@code source} ({@code length} bytes), still to be checked. */
    static void saveFinished(File target, String source, long length) throws IOException {
        Properties values = new Properties();
        values.setProperty("source", source);
        values.setProperty("length", Long.toString(length));
        values.setProperty("finished", "true");
        write(target, values);
    }

    /** Writes the note beside {@code target}; a null validator removes it, since such a file cannot be continued later. */
    static void save(File target, String source, String validator, long length) throws IOException {
        if (validator == null || !usable(validator)) {
            clear(target);
            return;
        }
        Properties values = new Properties();
        values.setProperty("source", source);
        values.setProperty("validator", validator.trim());
        values.setProperty("length", Long.toString(length > 0 ? length : -1));
        write(target, values);
    }

    private static void write(File target, Properties values) throws IOException {
        File note = noteFile(target);
        File temporary = new File(note.getPath() + ".tmp");
        try (OutputStream out = new FileOutputStream(temporary)) {
            values.store(out, null);
        }
        if (!temporary.renameTo(note)) {
            temporary.delete();
            throw new IOException("Cannot save the resume note");
        }
    }

    /** Removes the note; true when none is left. */
    static boolean clear(File target) {
        File note = noteFile(target);
        return !note.exists() || note.delete();
    }

    /** Deletes the partial file and its note; true when the partial file is gone. */
    static boolean discard(File target) {
        clear(target);
        return !target.exists() || target.delete();
    }

    /** For the log: what a kept or deleted partial file means. */
    static String describe(boolean kept, boolean deleted) {
        if (kept) return "kept for the next try";
        return deleted ? "deleted" : "not deleted";
    }
}
