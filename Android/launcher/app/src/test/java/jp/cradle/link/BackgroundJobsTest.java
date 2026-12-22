package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

import java.io.IOException;
import java.util.ArrayDeque;
import java.util.concurrent.Executor;
import java.util.concurrent.RejectedExecutionException;
import java.util.concurrent.atomic.AtomicInteger;
import org.junit.Test;

public class BackgroundJobsTest {
    /** Runs queued work only when the test says so, standing in for the worker thread. */
    private static final class Manual implements Executor {
        final ArrayDeque<Runnable> queued = new ArrayDeque<>();

        @Override public void execute(Runnable work) {
            queued.add(work);
        }

        void runNext() {
            queued.removeFirst().run();
        }
    }

    @Test
    public void aSecondStartWhileRunningIsRefusedAndRunsNothing() {
        Manual executor = new Manual();
        AtomicInteger runs = new AtomicInteger();
        BackgroundJobs.Job first = BackgroundJobs.start("single", "a", job -> runs.incrementAndGet(), executor);
        assertNotNull(first);
        assertNull(BackgroundJobs.start("single", "b", job -> runs.incrementAndGet(), executor));
        assertEquals(1, executor.queued.size());
        assertSame(first, BackgroundJobs.find("single"));
        executor.runNext();
        assertEquals(1, runs.get());
        assertSame(first, BackgroundJobs.collect("single"));
    }

    @Test
    public void aNewActivitySeesTheRunningJobsProgress() {
        Manual executor = new Manual();
        BackgroundJobs.Job[] running = new BackgroundJobs.Job[1];
        BackgroundJobs.start("progress", "TERMUX", job -> running[0] = job, executor);
        BackgroundJobs.Job found = BackgroundJobs.find("progress");
        assertEquals(-1, found.total());
        found.progress(40, 100);
        assertEquals(40, BackgroundJobs.find("progress").done());
        assertEquals(100, BackgroundJobs.find("progress").total());
        assertEquals("TERMUX", BackgroundJobs.find("progress").detail);
        assertNull("nothing to collect while it runs", BackgroundJobs.collect("progress"));
        executor.runNext();
        BackgroundJobs.collect("progress");
    }

    @Test
    public void theResultIsHandedOutOnceAndThenTheKeyIsFree() {
        Manual executor = new Manual();
        BackgroundJobs.start("once", "a", job -> { }, executor);
        executor.runNext();
        BackgroundJobs.Job done = BackgroundJobs.collect("once");
        assertNotNull(done);
        assertTrue(done.finished());
        assertNull(done.error());
        assertNull(BackgroundJobs.collect("once"));
        assertNull(BackgroundJobs.find("once"));
        assertNotNull(BackgroundJobs.start("once", "b", job -> { }, executor));
        executor.runNext();
        BackgroundJobs.collect("once");
    }

    @Test
    public void aFinishedJobStaysFindableUntilCollectedSoTheButtonStaysBusy() {
        Manual executor = new Manual();
        BackgroundJobs.start("held", "a", job -> { }, executor);
        executor.runNext();
        assertNotNull(BackgroundJobs.find("held"));
        assertNotNull(BackgroundJobs.collect("held"));
    }

    @Test
    public void aFailureIsKeptForTheCollector() {
        Manual executor = new Manual();
        IOException failure = new IOException("Checksum mismatch");
        BackgroundJobs.start("fail", "a", job -> { throw failure; }, executor);
        executor.runNext();
        assertSame(failure, BackgroundJobs.collect("fail").error());
    }

    @Test
    public void aRejectedStartEndsAsAFailureInsteadOfStayingBusy() {
        BackgroundJobs.Job job = BackgroundJobs.start("rejected", "a", running -> { },
            work -> { throw new RejectedExecutionException("no threads"); });
        assertTrue(job.finished());
        assertTrue(BackgroundJobs.collect("rejected").error() instanceof RejectedExecutionException);
    }

    @Test
    public void theWatcherHearsProgressAndTheEndAndAnOldActivityCannotUnhookANewOne() {
        Manual executor = new Manual();
        AtomicInteger oldCalls = new AtomicInteger(), newCalls = new AtomicInteger();
        Runnable oldWatcher = oldCalls::incrementAndGet, newWatcher = newCalls::incrementAndGet;
        BackgroundJobs.watch(oldWatcher);
        BackgroundJobs.Job job = BackgroundJobs.start("watched", "a", running -> running.progress(1, 2), executor);
        BackgroundJobs.watch(newWatcher);
        BackgroundJobs.unwatch(oldWatcher);
        executor.runNext();
        assertEquals(0, oldCalls.get());
        assertEquals(2, newCalls.get());
        assertTrue(job.finished());
        BackgroundJobs.unwatch(newWatcher);
        BackgroundJobs.collect("watched");
        assertNull(BackgroundJobs.find("watched"));
    }
}
