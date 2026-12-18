# The README's demo: bspeak room tui --demo, recorded with VHS (https://github.com/charmbracelet/vhs).
# Rebuild it with scripts/record-demo.sh, which publishes a Linux build and runs VHS in Docker.

Output docs/media/room-tui-demo.gif

Set Shell bash
Set FontSize 15
Set Width 1240
Set Height 700
Set Padding 18
Set WindowBar Colorful
Set BorderRadius 8
Set Theme { "name": "b-speak", "background": "#101418", "foreground": "#d8dee4", "cursor": "#059488", "selection": "#2a3138", "black": "#101418", "brightBlack": "#5c6670", "red": "#d1495b", "brightRed": "#e06c75", "green": "#3a9a5b", "brightGreen": "#56b679", "yellow": "#c08a1e", "brightYellow": "#d9a441", "blue": "#0c8bbb", "brightBlue": "#3aa7d6", "magenta": "#c0567f", "brightMagenta": "#d6789c", "cyan": "#059488", "brightCyan": "#2bb3a6", "white": "#d8dee4", "brightWhite": "#ffffff" }
Set PlaybackSpeed 1.5

Hide
Type "export PATH=/opt/bspeak:$PATH && clear && bspeak room tui --demo"
Enter
Sleep 500ms
Show

# Joining, talking, an interruption, hands up, a handoff, and pausing the mic: the first 51 s of the script.
Sleep 51s

Hide
Type "q"
