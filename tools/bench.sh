#!/usr/bin/env bash
# Codec shootout: encodes one reference many ways, scores each with VMAF.
#
#   bash bench.sh <reference.mkv> [outdir]
#
# Emits a TSV of: label, quality point, size, bitrate, VMAF mean, VMAF 1% low, encode fps,
# cpu seconds, and a hash of the encoder arguments. Compare rows at equal VMAF, never at equal
# quality setting.
#
# Resumable: a row already in results.tsv with the same label, quality point and encoder
# arguments, and a real score, is skipped, so a killed run can be restarted without redoing
# work. A row whose score failed (NA) is redone. An outdir belongs to one reference clip and
# one FFmpeg build (recorded in source.txt); pointing a different one at it is refused, since
# its cached rows would be silently mixed in. Each encode is bounded by TIMEOUT_S.

set -u
REF="${1:?usage: bench.sh <reference> [outdir]}"
OUT="${2:-$(dirname "$0")/bench}"
TIMEOUT_S="${TIMEOUT_S:-240}"
[ -f "$REF" ] || { echo "reference not found: $REF" >&2; exit 1; }
mkdir -p "$OUT"
# Absolute, both: score() runs ffmpeg from inside $OUT, where a relative path means nothing.
REF="$(cd "$(dirname "$REF")" && pwd)/$(basename "$REF")"
OUT="$(cd "$OUT" && pwd)"

SOURCE_ID="$(stat -c '%s %Y' "$REF") $(basename "$REF") | $(ffmpeg -hide_banner -version | head -1)"
if [ -s "$OUT/source.txt" ]; then
  if [ "$(cat "$OUT/source.txt")" != "$SOURCE_ID" ]; then
    echo "$OUT holds results for a different clip or FFmpeg build:" >&2
    echo "  there: $(cat "$OUT/source.txt")" >&2
    echo "  now:   $SOURCE_ID" >&2
    echo "Use another outdir, or empty this one." >&2
    exit 1
  fi
elif [ -s "$OUT/results.tsv" ]; then
  echo "$OUT has results.tsv but no source.txt, so its rows cannot be traced to a clip." >&2
  echo "Use another outdir, or empty this one." >&2
  exit 1
else
  printf "%s" "$SOURCE_ID" > "$OUT/source.txt"
fi

FRAMES=$(ffprobe -v error -select_streams v:0 -count_frames -show_entries stream=nb_read_frames -of csv=p=0 "$REF")
DUR=$(ffprobe -v error -show_entries format=duration -of csv=p=0 "$REF")
RW=$(ffprobe -v error -select_streams v:0 -show_entries stream=width -of csv=p=0 "$REF")
RH=$(ffprobe -v error -select_streams v:0 -show_entries stream=height -of csv=p=0 "$REF")
echo "reference: $REF" >&2
echo "  frames=$FRAMES duration=${DUR}s ${RW}x${RH} timeout=${TIMEOUT_S}s" >&2
echo >&2

TSV="$OUT/results.tsv"
if [ ! -s "$TSV" ]; then
  printf "label\tqp\tsize_mb\tkbps\tvmaf\tvmaf_low1\tenc_fps\tcpu_s\targs\n" > "$TSV"
fi

score() {   # score <distorted> -> "mean|low1"
  local d="$1" json="$OUT/_vmaf.json"
  rm -f "$json"
  # log_path must be RELATIVE: a Windows drive colon is parsed as ffmpeg's filter-option
  # separator and you silently get no log. A downscaled encode is scaled back to reference
  # resolution first, or its resolution loss would be invisible to VMAF.
  ( cd "$OUT" && ffmpeg -nostdin -hide_banner -v error -i "$d" -i "$REF" \
      -lavfi "[0:v]scale=$RW:$RH:flags=bicubic,setsar=1[dd];[dd][1:v]libvmaf=log_fmt=json:log_path=_vmaf.json:n_threads=8" \
      -f null - 2>"$OUT/_vmaf.err" )
  python - "$json" "$OUT/_vmaf.err" <<'PY'
import json,sys
try:
    d=json.load(open(sys.argv[1]))
except Exception:
    # Say why, or a run of NA rows looks like bad encodes rather than a broken scorer.
    try: why=next((l.strip() for l in open(sys.argv[2]) if l.strip()), "no VMAF log written")
    except Exception: why="no VMAF log written"
    print("    vmaf failed: " + why[:120], file=sys.stderr)
    print("NA|NA"); sys.exit()
vals=[f["metrics"]["vmaf"] for f in d.get("frames",[]) if "vmaf" in f.get("metrics",{})]
mean=d.get("pooled_metrics",{}).get("vmaf",{}).get("mean")
if mean is None and vals: mean=sum(vals)/len(vals)
vals.sort()
low1=vals[max(0,int(len(vals)*0.01))] if vals else None
f=lambda x: "NA" if x is None else "%.3f"%x
print(f"{f(mean)}|{f(low1)}")
PY
}

run() {   # run <label> <qp-label> <ffmpeg args...>
  local label="$1" qp="$2"; shift 2
  local ah; ah=$(printf '%s\0' "$@" | md5sum | cut -c1-12)

  # Reused only if the encoder arguments match and the row has a real score; a TIMEOUT is
  # kept too, since redoing it would only time out again. Anything else is redone, and its
  # old row removed so the TSV never holds two answers for one setting.
  if awk -F'\t' -v l="$label" -v q="$qp" -v a="$ah" \
       'NR>1 && $1==l && $2==q && $9==a && ($3=="TIMEOUT" || $5 ~ /^[0-9.]+$/) {found=1} END{exit !found}' "$TSV"; then
    printf "  %-24s %-6s (already done, skipped)\n" "$label" "$qp" >&2
    return
  fi
  awk -F'\t' -v l="$label" -v q="$qp" 'NR==1 || !($1==l && $2==q)' "$TSV" > "$TSV.tmp" && mv "$TSV.tmp" "$TSV"

  local slug; slug=$(echo "${label}_${qp}" | tr -cd 'A-Za-z0-9_')
  local out="$OUT/$slug.mkv"
  rm -f "$out"

  local log rc
  log=$(timeout "$TIMEOUT_S" ffmpeg -nostdin -hide_banner -benchmark -y -i "$REF" -an "$@" "$out" 2>&1)
  rc=$?
  if [ "$rc" = "124" ]; then
    printf "  %-24s %-6s TIMEOUT after %ss - too slow to be usable\n" "$label" "$qp" "$TIMEOUT_S" >&2
    printf "%s\t%s\tTIMEOUT\tNA\tNA\tNA\tNA\tNA\t%s\n" "$label" "$qp" "$ah" >> "$TSV"
    rm -f "$out"
    return
  fi
  if [ ! -s "$out" ]; then
    printf "  %-24s %-6s FAILED: %s\n" "$label" "$qp" \
      "$(echo "$log" | grep -iE 'error|failed' | head -1 | cut -c1-64)" >&2
    return
  fi

  local utime stime rtime cpu size kbps sc vmaf low1 fps mb calc
  utime=$(echo "$log" | grep -o 'utime=[0-9.]*' | tail -1 | cut -d= -f2)
  stime=$(echo "$log" | grep -o 'stime=[0-9.]*' | tail -1 | cut -d= -f2)
  rtime=$(echo "$log" | grep -o 'rtime=[0-9.]*' | tail -1 | cut -d= -f2)
  size=$(stat -c%s "$out")

  sc=$(score "$out"); vmaf="${sc%%|*}"; low1="${sc##*|}"

  calc=$(python "$(dirname "$0")/calc.py" "${utime:-0}" "${stime:-0}" "${rtime:-1}" "$size" "$DUR" "$FRAMES")
  cpu=$(echo "$calc" | cut -d' ' -f1)
  kbps=$(echo "$calc" | cut -d' ' -f2)
  fps=$(echo "$calc" | cut -d' ' -f3)
  mb=$(echo "$calc" | cut -d' ' -f4)

  printf "%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n" \
    "$label" "$qp" "$mb" "$kbps" "$vmaf" "$low1" "$fps" "$cpu" "$ah" >> "$TSV"
  printf "  %-24s %-6s %7s MB %7s kbps  vmaf=%-8s low1=%-8s %6s fps\n" \
    "$label" "$qp" "$mb" "$kbps" "$vmaf" "$low1" "$fps" >&2
}

# ============================================================================ AMF H.264
# -usage high_quality measured 9 fps at 1080p versus 177 fps for transcoding, a 19x
# collapse, so every AMF row stays on transcoding. QVBR runs 25-60 fps at 1080p, already
# marginal for live 60fps and hopeless at 3440x1440 - and because VBAQ requires a non-CQP
# mode, VBAQ is unavailable for live capture. CQP is therefore the only viable family;
# one QVBR row is kept purely for the record.

AMF=(-c:v h264_amf -usage transcoding -quality quality)

for q in 18 20 22 24 26 28; do
  run "amf-cqp-bf0" "$q" "${AMF[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 0
done
for q in 18 22 26; do
  run "amf-cqp-bf3" "$q" "${AMF[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 3
done
for q in 18 22 26; do
  run "amf-cqp-bf3-g120" "$q" "${AMF[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 3 -g 120
done
run "amf-qvbr-vbaq-record" 30 "${AMF[@]}" -rc qvbr -qvbr_quality_level 30 -vbaq 1 -bf 3

# ============================================================================= AMF HEVC
# hevc_amf rejects qvbr outright (Init() failed with error 4), so cqp only.
for q in 20 24 28; do
  run "amf-hevc-cqp" "$q" -c:v hevc_amf -usage transcoding -quality quality -rc cqp \
      -qp_i "$q" -qp_p "$q" -bf 0 -g 120
done

# ================================================================================== x264
for q in 20 24 28; do
  run "x264-veryfast" "$q" -c:v libx264 -preset veryfast -crf "$q" -g 120 -pix_fmt yuv420p
done
for q in 20 24 28; do
  run "x264-medium" "$q" -c:v libx264 -preset medium -crf "$q" -g 120 -pix_fmt yuv420p
done
run "x264-slow" 24 -c:v libx264 -preset slow -crf 24 -g 120 -pix_fmt yuv420p

# ================================================================================== x265
for q in 22 26 30; do
  run "x265-fast" "$q" -c:v libx265 -preset fast -crf "$q" -g 120 -pix_fmt yuv420p
done
run "x265-medium" 26 -c:v libx265 -preset medium -crf 26 -g 120 -pix_fmt yuv420p

# ==================================================== half resolution (the OBS approach)
# PD2 upscales 2D sprite art, so a large share of pixels carry no real detail and halving
# resolution may cost less here than it would for native-resolution content.
HALF_W=$((RW / 2)); HALF_H=$((RH / 2))
SCALE="scale=$HALF_W:$HALF_H:flags=bicubic"
for q in 18 22; do
  run "amf-half-cqp-bf3" "$q" -vf "$SCALE" "${AMF[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 3 -g 120
done
run "x264-half-medium" 20 -vf "$SCALE" -c:v libx264 -preset medium -crf 20 -g 120 -pix_fmt yuv420p

echo >&2
echo "results: $TSV" >&2
