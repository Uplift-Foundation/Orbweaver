#!/usr/bin/env bash
# Adds, removes or reports the one marked block in ~/.zshenv that lets a command
# run over ssh find tmux and the agent CLIs (CB-556).
#
#   headless-path.sh add      # write (or refresh) the block
#   headless-path.sh remove   # take it out again, leaving every other byte
#   headless-path.sh status   # prints on, off or damaged
#
# Why this exists: sshd hands `ssh host command` a bare PATH and zsh reads only
# ~/.zshenv for a shell that is neither a login nor an interactive one, so a
# claude started that way cannot find Homebrew's tmux and a teammate it spawns
# fails with "Could not determine current tmux pane/window". Every zsh reads
# ~/.zshenv, so a small loop there is the one place that reaches those shells.
#
# One script, so install-hooks.sh (the install, the updater and the startup
# repair all reach it through --keepalive-only) and the app's Settings switch
# share one implementation. The setting itself is OrbweaverSettings'
# headlessShellPath; this script knows nothing about it.
#
# The target is ${ORBWEAVER_ZSHENV:-$HOME/.zshenv}; the variable is the test
# seam, and nothing here ever writes anywhere else.
#
#  - add prepends the block, so removing it restores the original bytes
#    exactly (a file with no final newline needs no special case) and the
#    user's own later lines still win. A block that is already there has its
#    contents rewritten in place and nothing else touched; a second one is
#    collapsed into the first.
#  - A file this script had to create says so on its start line, and remove
#    deletes it again when nothing else is left in it.
#  - A start with no end, an end with no start, or nesting is refused: exit 1,
#    nothing written. Guessing which bytes are ours is how a user's own lines
#    get eaten.
#  - A symlinked ~/.zshenv is written at its target and stays a link. Every
#    write is a temp file beside the target renamed onto it, mode kept.
#  - macOS only. Elsewhere it exits 0 and writes nothing.
set -uo pipefail

MODE="${1:-}"
case "$MODE" in
    add|remove|status) ;;
    *) echo "usage: headless-path.sh add|remove|status" >&2; exit 2 ;;
esac

[[ "$(uname -s)" == Darwin ]] || exit 0

TARGET="${ORBWEAVER_ZSHENV:-${HOME:-}/.zshenv}"
[[ -n "$TARGET" && "$TARGET" != /.zshenv ]] || { echo "headless-path: no home directory" >&2; exit 1; }

exec perl -e '
use strict; use warnings;
use File::Basename qw(dirname);

my ($mode, $target) = @ARGV;

my $start   = "# >>> orbweaver headless-path >>>";
my $created = "# >>> orbweaver headless-path (created this file) >>>";
my $end     = "# <<< orbweaver headless-path <<<";
my $body = <<'"'"'BODY'"'"';
# Orbweaver added this block so a command run over ssh without a login shell
# finds tmux and the agent CLIs. Turn it off in Orbweaver'"'"'s Settings.
for _ow_dir in "$HOME/.local/bin" /usr/local/bin /opt/homebrew/sbin /opt/homebrew/bin; do
  if [[ -d $_ow_dir && ":$PATH:" != *":$_ow_dir:"* ]]; then PATH="$_ow_dir:$PATH"; fi
done
unset _ow_dir
export PATH
BODY
sub block { my ($first) = @_; return "$first\n$body$end\n"; }

# A link is written at its target, so it stays a link.
for (1 .. 40) {
    last unless -l $target;
    my $l = readlink $target;
    $target = $l =~ m{^/} ? $l : dirname($target) . "/$l";
}

my $exists = -e $target;
my $data = "";
if ($exists) {
    open my $in, "<:raw", $target or do { print STDERR "headless-path: cannot read $target: $!\n"; exit 1 };
    local $/; $data = <$in>; close $in;
    $data = "" unless defined $data;
}

# Split into lines keeping their terminators, so a missing final newline is
# carried through untouched.
my @lines = $data =~ /([^\n]*\n|[^\n]+)/g;
my @out; my $blocks = 0; my $inside = 0; my $first_start; my $made = 0; my $placed = 0;
for my $line (@lines) {
    (my $bare = $line) =~ s/\n\z//;
    if ($bare eq $start || $bare eq $created) {
        if ($inside) { print STDERR "headless-path: damaged markers in $target (nested start), nothing written\n"; exit 1 }
        $inside = 1; $blocks++;
        $made = 1 if $bare eq $created;
        $first_start = $bare unless defined $first_start;
        if ($mode eq "add" && !$placed) { push @out, block($first_start); $placed = 1 }
        next;
    }
    if ($bare eq $end) {
        unless ($inside) { print STDERR "headless-path: damaged markers in $target (end with no start), nothing written\n"; exit 1 }
        $inside = 0; next;
    }
    push @out, $line unless $inside;
}
if ($inside) { print STDERR "headless-path: damaged markers in $target (start with no end), nothing written\n"; exit 1 }

if ($mode eq "status") { print $blocks ? "on\n" : "off\n"; exit 0 }

my $result;
if ($mode eq "add") {
    if ($blocks) { $result = join "", @out }
    else { $result = block($exists ? $start : $created) . join "", @out }
} else {
    exit 0 unless $blocks;
    $result = join "", @out;
    if ($made && $result eq "") { unlink $target or do { print STDERR "headless-path: cannot remove $target: $!\n"; exit 1 }; exit 0 }
}

my $perm = $exists ? ((stat $target)[2] & 07777) : 0644;
my $tmp = dirname($target) . "/." . ($target =~ s{.*/}{}r) . ".orbweaver-tmp.$$";
open my $out, ">:raw", $tmp or do { print STDERR "headless-path: cannot write beside $target: $!\n"; exit 1 };
print $out $result; close $out or do { unlink $tmp; print STDERR "headless-path: write failed: $!\n"; exit 1 };
chmod $perm, $tmp;
rename $tmp, $target or do { unlink $tmp; print STDERR "headless-path: cannot replace $target: $!\n"; exit 1 };
exit 0;
' -- "$MODE" "$TARGET"
