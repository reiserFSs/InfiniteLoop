package jp.cradle.link;

import static org.junit.Assert.*;

import java.util.ArrayDeque;
import java.util.concurrent.Executor;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.atomic.AtomicInteger;
import org.junit.Test;

public final class InstallSessionWorkTest {
    @Test public void aSlowInstallerDoesNotRunOnTheCallerOrQueueMorePolls() {
        ArrayDeque<Runnable> worker = new ArrayDeque<>();
        InstallSessionWork work = new InstallSessionWork(worker::add);
        AtomicInteger calls = new AtomicInteger();
        assertTrue(work.start(calls::incrementAndGet));
        assertEquals(0, calls.get());
        for (int i = 0; i < 100; i++) assertFalse(work.start(calls::incrementAndGet));
        assertEquals(1, worker.size());
        worker.remove().run();
        assertEquals(1, calls.get());
        assertTrue(work.start(calls::incrementAndGet));
        worker.remove().run();
        assertEquals(2, calls.get());
    }

    @Test public void aFailedQueryDoesNotKeepTheWorkerReserved() {
        ArrayDeque<Runnable> worker = new ArrayDeque<>();
        InstallSessionWork work = new InstallSessionWork(worker::add);
        assertTrue(work.start(() -> { throw new IllegalStateException("installer unavailable"); }));
        assertThrows(IllegalStateException.class, () -> worker.remove().run());
        assertTrue(work.start(() -> { }));
        worker.remove().run();
    }

    @Test public void aRejectedSubmissionAlsoReleasesTheReservation() {
        AtomicInteger attempts = new AtomicInteger();
        Executor executor = task -> {
            if (attempts.getAndIncrement() == 0) throw new RejectedExecutionException();
            task.run();
        };
        InstallSessionWork work = new InstallSessionWork(executor);
        assertThrows(RejectedExecutionException.class, () -> work.start(() -> { }));
        assertTrue(work.start(() -> { }));
        assertEquals(2, attempts.get());
    }
}
