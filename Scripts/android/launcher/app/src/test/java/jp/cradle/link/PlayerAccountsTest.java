package jp.cradle.link;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.fail;

import java.io.IOException;
import java.util.Arrays;

import org.junit.Test;

public class PlayerAccountsTest {
    @Test
    public void theFirstLineIsTheCurrentAccountAndTheRestAreTheChoices() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("foki\r\nfoki\nsecond\n\nsecond\n");
        assertEquals("foki", listing.current);
        assertEquals(Arrays.asList("foki", "second"), listing.users);
    }

    @Test
    public void aUidAfterATabMarksTheNewestAccount() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("player-1\nplayer-3\t10007\nfoki\t10001\nplayer-1\t10004\n");
        assertEquals(Arrays.asList("player-3", "foki", "player-1"), listing.users);
        assertEquals(Arrays.asList(10007L, 10001L, 10004L), listing.uids);
        assertEquals(0, listing.latestIndex());
        assertEquals(-1, PlayerAccounts.parse("a\nplayer-1\n").latestIndex());
    }

    @Test
    public void aServerWithNoAccountsYieldsAnEmptyListing() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("\n");
        assertEquals("", listing.current);
        assertEquals(0, listing.users.size());
    }

    @Test
    public void onlyAnExistingAccountThatIsNotAlreadyInUseIsSwitchedTo() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("foki\nfoki\nsecond\n");
        assertEquals("second", PlayerAccounts.pending(listing, "second"));
        assertNull(PlayerAccounts.pending(listing, "foki"));
        assertNull(PlayerAccounts.pending(listing, "gone"));
        assertNull(PlayerAccounts.pending(listing, null));
        assertNull(PlayerAccounts.pending(listing, ""));
    }

    @Test
    public void theBodyFollowsTheHeadersOfASuccessfulResponse() throws IOException {
        assertEquals("foki\nsecond\n", PlayerAccounts.body("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\nfoki\nsecond\n"));
    }

    @Test
    public void anyOtherStatusIsAFailure() {
        try {
            PlayerAccounts.body("HTTP/1.1 404 Not Found\r\n\r\n");
            fail();
        } catch (IOException expected) {
            assertEquals("Server answered 404", expected.getMessage());
        }
    }
}
