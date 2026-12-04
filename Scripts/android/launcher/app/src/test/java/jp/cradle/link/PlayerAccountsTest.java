package jp.cradle.link;

import static org.junit.Assert.assertEquals;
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
    public void uidAndPlayerNameFollowTheUsernameAfterTabs() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("player-1\nplayer-3\t10007\t\nfoki\t10001\tCommandant\nplayer-1\t10004\tAki\nplayer-1\t1\tdup\n");
        assertEquals(Arrays.asList("player-3", "foki", "player-1"), listing.users);
        assertEquals(Arrays.asList(10007L, 10001L, 10004L), listing.uids);
        assertEquals(Arrays.asList("", "Commandant", "Aki"), listing.names);
        assertEquals(Arrays.asList(-1L, -1L), PlayerAccounts.parse("a\nplayer-1\nx\n").uids);
    }

    @Test
    public void theLabelShowsTheNameOrUsernameTheUidAndMarksTheAccountInUse() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("player-1\nplayer-3\t10007\t\nplayer-1\t10004\tAki\nold\n");
        assertEquals("player-3 · UID 10007", PlayerAccounts.label(listing, 0, "%1$s · UID %2$d", "%1$s · UID %2$d · last used"));
        assertEquals("Aki · UID 10004 · last used", PlayerAccounts.label(listing, 1, "%1$s · UID %2$d", "%1$s · UID %2$d · last used"));
        assertEquals("old", PlayerAccounts.label(listing, 2, "%1$s · UID %2$d", "%1$s · UID %2$d · last used"));
    }

    @Test
    public void aServerWithNoAccountsYieldsAnEmptyListing() {
        PlayerAccounts.Listing listing = PlayerAccounts.parse("\n");
        assertEquals("", listing.current);
        assertEquals(0, listing.users.size());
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
