package jp.cradle.link;

import static org.junit.Assert.assertEquals;

import org.junit.Test;

public final class ConnectionViewTest {
    @Test
    public void saysWherePlayConnects() {
        assertEquals(ConnectionView.Status.LOCAL, ConnectionView.of(false, false, true).status);
        assertEquals(StatusTone.NEUTRAL, ConnectionView.of(false, false, true).tone);
        assertEquals(ConnectionView.Status.CUSTOM, ConnectionView.of(true, true, true).status);
        assertEquals(StatusTone.NEUTRAL, ConnectionView.of(true, true, true).tone);
    }

    @Test
    public void aSettingThatCannotBeUsedComesFirst() {
        assertEquals(ConnectionView.Status.CUSTOM_ADDRESS, ConnectionView.of(true, false, false).status);
        assertEquals(StatusTone.ATTENTION, ConnectionView.of(true, false, false).tone);
        assertEquals(ConnectionView.Status.PROXY_INVALID, ConnectionView.of(false, false, false).status);
        assertEquals(StatusTone.BAD, ConnectionView.of(true, true, false).tone);
    }
}
