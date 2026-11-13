# Runs on every boot. Kept tiny so a bug in the terminal code still leaves a usable REPL.
try:
    import pos_terminal
    pos_terminal.run()
except Exception as e:
    import sys
    sys.print_exception(e)
