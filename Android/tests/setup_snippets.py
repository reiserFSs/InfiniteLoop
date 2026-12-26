"""Pieces of setup.sh that the tests run on their own."""

BEGIN = "# --- diagnostics: begin ---"
END = "# --- diagnostics: end ---"


def diagnostics(setup: str) -> str:
    """The diagnostic helpers (trace, timed, proc_info, ...) that the extracted functions call.

    Prepended to a test script, they keep diagnostic output off (trace_on=0) unless the script turns it on."""
    return setup[setup.index(BEGIN):setup.index(END)] + "\n"


# wait_listening checks its ports through poll_ports. A test that stands in for the port checks with a listening() of its own
# adds this after it, so that wait_listening asks that listening() instead.
POLL_PORTS_BY_LISTENING = (
    'poll_ports() { local port; shift 2; ports_up=0; '
    'for port; do listening "$port" || break; ports_up=$((ports_up + 1)); done; }\n'
)
