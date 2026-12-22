package jp.cradle.link;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public final class OutboundProxyTest {
    @Test public void validatesUnauthenticatedProxyOrigins() {
        assertEquals("", OutboundProxy.normalize("  "));
        assertEquals("http://example.com:8080", OutboundProxy.normalize(" http://example.com:8080/ "));
        assertEquals("socks5://[::1]:1080", OutboundProxy.normalize("socks5://[::1]:1080"));
        assertEquals("http://localhost:18086", OutboundProxy.normalize("http://localhost:18086"));
        for (String value : new String[] {"https://host:80", "socks5://user:pass@host:1080", "http://host", "http://host:0", "http://host:65536", "http://host:123/path", "http://host:123?x=1", "http://host:123#x", "http://[fe80::1%25eth0]:80", "http://localhost:18084", "socks5://LOCALHOST:18085", "http://127.0.0.1:18085", "socks5://[::1]:18084", "http://127.0.0.1:18087", "socks5://[::1]:18087"}) {
            assertNull(value, OutboundProxy.normalize(value));
        }
    }

    @Test public void passesOptionalProxyOnlyToStartCommands() {
        assertArrayEquals(new String[] {"start"}, OutboundProxy.arguments(false, null, ""));
        assertArrayEquals(new String[] {"start", "http://host:80"}, OutboundProxy.arguments(false, null, "http://host:80"));
        assertArrayEquals(new String[] {"relay-only", "https://game:443"}, OutboundProxy.arguments(true, "https://game:443", ""));
        assertArrayEquals(new String[] {"relay-only", "https://game:443", "socks5://host:1080"}, OutboundProxy.arguments(true, "https://game:443", "socks5://host:1080"));
    }
}
