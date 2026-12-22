package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.util.Base64;
import java.util.concurrent.TimeUnit;
import java.util.zip.Inflater;
import org.junit.Assume;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class ScriptPayloadTest {
    @Rule public TemporaryFolder temporaryFolder = new TemporaryFolder();

    /** The repository's Android folder, found from the test's working folder (Gradle runs tests in Android/launcher/app). */
    private static File androidRoot() {
        for (File dir = new File(System.getProperty("user.dir")).getAbsoluteFile(); dir != null; dir = dir.getParentFile()) {
            if (new File(dir, "runtime/clientcdn.py").isFile() && new File(dir, "launcher").isDirectory()) return dir;
            if (new File(dir, "Android/runtime/clientcdn.py").isFile()) return new File(dir, "Android");
        }
        throw new AssertionError("Android/runtime/clientcdn.py not found above " + System.getProperty("user.dir"));
    }

    private static byte[] inflate(byte[] packed) throws Exception {
        Inflater inflater = new Inflater();
        try {
            inflater.setInput(packed);
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buffer = new byte[8192];
            while (!inflater.finished()) {
                int count = inflater.inflate(buffer);
                if (count == 0 && !inflater.finished() && (inflater.needsInput() || inflater.needsDictionary()))
                    throw new AssertionError("truncated");
                out.write(buffer, 0, count);
            }
            return out.toByteArray();
        } finally {
            inflater.end();
        }
    }

    /**
     * Every script the launcher sends to Termux as one argument must stay under 100000 bytes (Linux refuses one argument
     * past 131072): clientcdn.py and modctl.py as ClientCdnCommand encodes them, update-runtime.sh as the bash -c text.
     */
    @Test
    public void everyScriptArgumentStaysWellUnderTheKernelLimit() throws Exception {
        File android = androidRoot();
        String[] encoded = {"runtime/clientcdn.py", "runtime/modctl.py"};
        for (String path : encoded) {
            byte[] source = Files.readAllBytes(new File(android, path).toPath());
            String argument = ScriptPayload.encode(source);
            assertTrue(path + " encodes to " + argument.length() + " bytes, over " + ScriptPayload.MAX_ARGUMENT_BYTES,
                ScriptPayload.fits(argument));
            assertArrayEquals(path, source, inflate(Base64.getDecoder().decode(argument)));
        }
        String update = new String(Files.readAllBytes(
            new File(android, "launcher/app/src/main/assets/update-runtime.sh").toPath()), StandardCharsets.UTF_8);
        assertTrue("update-runtime.sh is " + update.length() + " characters, sent as one bash -c argument",
            ScriptPayload.fits(update));
    }

    @Test
    public void encodingIsOneLineOfBase64AndRoundTrips() throws Exception {
        byte[] script = "print('x')\n".repeat(5000).getBytes(StandardCharsets.UTF_8);
        String argument = ScriptPayload.encode(script);
        assertFalse(argument.contains("\n"));
        assertTrue(argument.length() < script.length / 10);
        assertArrayEquals(script, inflate(Base64.getDecoder().decode(argument)));
        assertArrayEquals(new byte[0], inflate(Base64.getDecoder().decode(ScriptPayload.encode(new byte[0]))));
    }

    @Test
    public void fitsCountsUtf8Bytes() {
        assertTrue(ScriptPayload.fits("a".repeat(ScriptPayload.MAX_ARGUMENT_BYTES)));
        assertFalse(ScriptPayload.fits("a".repeat(ScriptPayload.MAX_ARGUMENT_BYTES + 1)));
        assertFalse(ScriptPayload.fits("\u00e9".repeat(ScriptPayload.MAX_ARGUMENT_BYTES / 2 + 1)));
        assertFalse(ScriptPayload.fits(null));
    }

    private static int unpack(String input, File output) throws Exception {
        Process process;
        try {
            // Redirect stdout so a full pipe cannot block Python while this test waits for it to exit.
            process = new ProcessBuilder("python3", "-I", "-c", ScriptPayload.UNPACK)
                .redirectOutput(output)
                .redirectError(ProcessBuilder.Redirect.INHERIT)
                .start();
        } catch (java.io.IOException noPython) {
            Assume.assumeTrue("python3 not available", false);
            throw noPython;
        }
        try {
            try (OutputStream stdin = process.getOutputStream()) {
                stdin.write(input.getBytes(StandardCharsets.US_ASCII));
            }
            assertTrue("Python unpack timed out", process.waitFor(30, TimeUnit.SECONDS));
            return process.exitValue();
        } finally {
            if (process.isAlive()) process.destroyForcibly();
        }
    }

    /** The Termux side: python3 running UNPACK gives back the exact script, and a damaged payload exits non-zero. */
    @Test
    public void pythonUnpacksWhatJavaPacked() throws Exception {
        byte[] source = Files.readAllBytes(new File(androidRoot(), "runtime/modctl.py").toPath());
        File output = temporaryFolder.newFile();
        assertEquals(0, unpack(ScriptPayload.encode(source), output));
        assertArrayEquals(source, Files.readAllBytes(output.toPath()));
        assertTrue(unpack("not base64 at all!", output) != 0);
        String plainText = Base64.getEncoder().encodeToString("plain text".getBytes(StandardCharsets.UTF_8));
        assertTrue(unpack(plainText, output) != 0);
    }
}
