#!/usr/bin/env bash
# Disc Image Studio helper (CD-R audio route). Run from anywhere.
#   ./disc.sh check              - is the drive + blank CD-R ok? prints sector count
#   ./disc.sh make <image> [r0 r1] - generate output/<name>.wav (+preview png)
#   ./disc.sh burn <name>        - burn output/<name>.wav to the blank CD-R
#   ./disc.sh test <name>        - dummy burn (laser off, writes nothing)
#   ./disc.sh erase [-y] [full]  - ERASE a CD-RW (everything on it is lost)
set -euo pipefail
cd "$(dirname "$0")"
DIS=./bin/disc-image-studio; DEV=/dev/sr0; SPEED=${SPEED:-16}
need() { command -v wodim >/dev/null || { echo "Install burner first: sudo apt install wodim"; exit 1; }; }
sectors() { wodim dev=$DEV -atip 2>/dev/null | awk '/ATIP start of lead out/{print $6}'; }

case "${1:-}" in
  check)
    need; wodim dev=$DEV -atip 2>&1 | grep -E 'Manuf|Disk type|lead out|Is not erasable|Is erasable' || true
    s=$(sectors); [[ -n "$s" ]] && echo "OK: blank CD-R with $s sectors" || echo "No blank CD-R detected";;
  make)
    img=${2:?image path}; name=$(basename "${img%.*}")
    s=$(command -v wodim >/dev/null && sectors || true); s=${s:-359849}
    geo=(--sectors "$s"); [[ -n "${3:-}" ]] && geo+=(--r0 "$3" --r1 "$4")
    echo "Generating $name with $s sectors ${3:+(r0=$3 r1=$4)}..."
    $DIS cd-generate --input "$img" --output "output/$name.wav" "${geo[@]}" \
         --tone-dither 0.75 --tone-levels 2 --interleave true
    $DIS cd-preview-track --track "output/$name.wav" --output "output/$name-preview.png"
    echo "Done. Preview: output/$name-preview.png";;
  burn)
    need; name=${2:?name}; f="output/$name.wav"; [[ -f $f ]] || { echo "missing $f"; exit 1; }
    s=$(sectors); [[ -n "$s" ]] || { echo "No blank CD-R in drive"; exit 1; }
    echo "Burning $f at ${SPEED}x (disc has $s sectors)..."
    wodim dev=$DEV speed=$SPEED -dao -audio -v "$f" && eject $DEV;;
  test)
    need; name=${2:?name}; f="output/$name.wav"; [[ -f $f ]] || { echo "missing $f"; exit 1; }
    [[ -n "$(sectors)" ]] || { echo "No blank CD-R in drive"; exit 1; }
    echo "Dummy burn of $f at ${SPEED}x (laser off)..."
    wodim dev=$DEV speed=$SPEED -dao -dummy -audio -v "$f" && echo "Dummy burn OK - real burn should work";;
  erase)
    need; shift; yes=""; mode=fast
    for a in "$@"; do [[ $a == -y ]] && yes=1; [[ $a == full ]] && mode=all; done
    wodim dev=$DEV -atip 2>&1 | grep -q 'Is erasable' || { echo "Not a CD-RW (or no disc) - cannot erase"; exit 1; }
    if [[ -z $yes ]]; then read -rp "Erase EVERYTHING on the CD-RW in $DEV? Type yes: " r; [[ $r == yes ]] || { echo aborted; exit 1; }; fi
    echo "Erasing ($mode)..."; wodim dev=$DEV blank=$mode -v && echo "Erased - disc is blank now";;
  *) sed -n '2,7p' "$0";;
esac
