"""Pieces of setup.sh that the tests run on their own."""

BEGIN = "# --- diagnostics: begin ---"
END = "# --- diagnostics: end ---"


def diagnostics(setup: str) -> str:
    """The diagnostic helpers (trace, timed, proc_info, ...) that the extracted functions call.

    Prepended to a test script, they keep diagnostic output off (trace_on=0) unless the script turns it on."""
    return setup[setup.index(BEGIN):setup.index(END)] + "\n"
