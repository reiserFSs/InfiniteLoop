package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import org.junit.Assume;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public final class TermuxCommandsTest {
    @Rule public final TemporaryFolder temporary = new TemporaryFolder();

    @Test
    public void statusIncludesOnlyTheRevisionFromTheInstalledServer() throws Exception {
        Assume.assumeTrue(File.separatorChar == '/');
        Path home = temporary.getRoot().toPath();
        Path current = home.resolve(".local/share/infinite-loop/current");
        Path server = Files.createDirectories(current.resolve("server"));
        String installed = "{\"installed\":true,\"version\":\"1.5.0\"}";
        Files.write(current.resolve("setup.sh"), ("echo '" + installed + "'\n").getBytes(StandardCharsets.UTF_8));
        assertEquals(installed, status(home));
        String commit = "0123456789abcdef0123456789abcdef01234567";
        Files.write(server.resolve("server-revision"), (commit + "\n").getBytes(StandardCharsets.UTF_8));
        assertEquals("{\"installed\":true,\"version\":\"1.5.0\",\"serverRevision\":\"" + commit + "\"}", status(home));
        Files.write(current.resolve("setup.sh"), "echo '{\"installed\":false}'\n".getBytes(StandardCharsets.UTF_8));
        assertEquals("{\"installed\":false}", status(home));
        Files.write(current.resolve("setup.sh"), ("echo '" + installed + "'\n").getBytes(StandardCharsets.UTF_8));
        Files.write(server.resolve("server-revision"), "unexpected\n".getBytes(StandardCharsets.UTF_8));
        assertEquals(installed, status(home));
    }

    @Test
    public void onlinePlayIsAVariableThatAnOlderSetupDoesNotTrip() throws Exception {
        Assume.assumeTrue(File.separatorChar == '/');
        Path home = temporary.getRoot().toPath();
        Path current = Files.createDirectories(home.resolve(".local/share/infinite-loop/current"));
        Files.write(current.resolve("setup.sh"), "echo \"online=${INFINITE_LOOP_ONLINE:-unset} arguments=$*\"\n".getBytes(StandardCharsets.UTF_8));
        assertEquals("online=1 arguments=start", run(home, TermuxCommands.start(true, "start")));
        assertEquals("online=unset arguments=start http://proxy:1", run(home, TermuxCommands.start(false, "start", "http://proxy:1")));
        assertEquals("setup start", TermuxCommands.describe(TermuxCommands.start(true, "start")));
    }

    private static String run(Path home, String[] arguments) throws Exception {
        java.util.List<String> line = new java.util.ArrayList<>(java.util.List.of("bash"));
        line.addAll(java.util.List.of(arguments));
        ProcessBuilder command = new ProcessBuilder(line).redirectErrorStream(true);
        command.environment().put("HOME", home.toString());
        command.environment().remove("INFINITE_LOOP_ONLINE");
        Process process = command.start();
        String output = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8).trim();
        assertEquals(output, 0, process.waitFor());
        return output;
    }

    private static String status(Path home) throws Exception {
        String[] arguments = TermuxCommands.status();
        ProcessBuilder command = new ProcessBuilder("bash", arguments[0], arguments[1]).redirectErrorStream(true);
        command.environment().put("HOME", home.toString());
        Process process = command.start();
        String output = new String(process.getInputStream().readAllBytes(), StandardCharsets.UTF_8).trim();
        assertEquals(output, 0, process.waitFor());
        return output;
    }
}
