package jp.cradle.link;

import java.io.ByteArrayOutputStream;
import java.util.Base64;
import java.util.zip.Deflater;

/**
 * A script sent to Termux as one command-line argument, without Android types (see ScriptPayloadTest).
 *
 * <p>Linux limits one argument to 131072 bytes (MAX_ARG_STRLEN), and Termux's RUN_COMMAND passes every argument through
 * exec: a script past it fails with "Argument list too long" before any of it runs. clientcdn.py and modctl.py were sent as
 * plain base64 (about 70k characters each), so a few more features would have broken every MOD and game-file action.
 * They now go zlib-compressed before base64 (about a quarter of the size), and {@link #UNPACK} turns them back on the
 * Termux side with python3, which every runtime has.
 */
final class ScriptPayload {
    /** The most one encoded argument may take, well under MAX_ARG_STRLEN (131072), so that growth shows in a test first. */
    static final int MAX_ARGUMENT_BYTES = 100_000;

    /**
     * python3 code that reads one encoded payload on standard input and writes the script it holds on standard output;
     * a damaged payload exits non-zero (binascii or zlib error), so a shell with {@code set -e} stops there.
     */
    static final String UNPACK = "import base64,sys,zlib; "
        + "sys.stdout.buffer.write(zlib.decompress(base64.b64decode(sys.stdin.buffer.read(), validate=True)))";

    private ScriptPayload() { }

    /** The script's bytes as one argument: zlib (RFC 1950) at the best compression, then base64 without line breaks. */
    static String encode(byte[] script) {
        Deflater deflater = new Deflater(Deflater.BEST_COMPRESSION);
        try {
            deflater.setInput(script);
            deflater.finish();
            ByteArrayOutputStream packed = new ByteArrayOutputStream(Math.max(64, script.length / 3));
            byte[] buffer = new byte[8192];
            while (!deflater.finished()) packed.write(buffer, 0, deflater.deflate(buffer));
            return Base64.getEncoder().encodeToString(packed.toByteArray());
        } finally {
            deflater.end();
        }
    }

    /** Whether an argument stays within {@link #MAX_ARGUMENT_BYTES} once sent (UTF-8, as exec passes it). */
    static boolean fits(String argument) {
        return argument != null && argument.getBytes(java.nio.charset.StandardCharsets.UTF_8).length <= MAX_ARGUMENT_BYTES;
    }
}
