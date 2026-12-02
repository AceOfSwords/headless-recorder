#!/usr/bin/env bash
# Codec shootout: encodes one reference many ways, scores each with VMAF.
#
#   bash bench.sh <reference.mkv> [outdir]
#
# Emits a TSV of: label, quality point, size, bitrate, VMAF mean, VMAF 1% low, encode fps,
# cpu seconds, a hash of the encoder arguments, and chroma SSIM in dB. Compare rows at equal
# VMAF, never at equal quality setting.
#
# VMAF scores luma only. It is blind to colour, so it cannot see what 4:2:0 does to coloured
# text, and two encodes with identical VMAF can differ badly there. chroma_db is the SSIM of
# the U and V planes, compared at the reference's own chroma resolution, so it only means
# something against a 4:4:4 reference (see README). Higher is better. It is in dB,
# -10*log10(1-ssim), so equal steps are equal improvements.
#
# A whole-frame average dilutes text, which may cover a few percent of the picture. With
# TEXT_CROP=w:h:x:y (a rectangle in the reference's pixels, chosen where text sits for most
# of the clip), text_y_db and text_c_db are the SSIM of luma and of chroma inside that
# rectangle only. Without it they are NA. Rows already scored without it are not re-encoded:
# their encodes are still in the outdir, so only the text score is added.
#
# SETS picks which groups run (default: all), e.g.  SETS="hevc hevc-rc chroma" bash bench.sh ...
# Groups: h264 hevc hevc-rc chroma x264 x264-full x265 half.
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
RPF=$(ffprobe -v error -select_streams v:0 -show_entries stream=pix_fmt -of csv=p=0 "$REF")
SETS="${SETS:-h264 hevc hevc-rc chroma x264 x264-full x265 half}"
echo "reference: $REF" >&2
echo "  frames=$FRAMES duration=${DUR}s ${RW}x${RH} $RPF timeout=${TIMEOUT_S}s sets: $SETS" >&2
case "$RPF" in
  yuv444p*|yuvj444p*) ;;
  *) echo "  NOTE: the reference is not 4:4:4, so chroma_db cannot see chroma subsampling loss." >&2 ;;
esac
echo >&2

TEXT_CROP="${TEXT_CROP:-}"
if [ -n "$TEXT_CROP" ]; then
  echo "$TEXT_CROP" | grep -Eq '^[0-9]+:[0-9]+:[0-9]+:[0-9]+$' \
    || { echo "TEXT_CROP must be w:h:x:y, got: $TEXT_CROP" >&2; exit 1; }
  echo "  text region: $TEXT_CROP" >&2
fi

TSV="$OUT/results.tsv"
if [ ! -s "$TSV" ]; then
  printf "label\tqp\tsize_mb\tkbps\tvmaf\tvmaf_low1\tenc_fps\tcpu_s\targs\tchroma_db\ttext_y_db\ttext_c_db\n" > "$TSV"
else
  # Results from before a column existed. They are kept; a row missing a score is completed
  # when next reached, because a row is only reused once it has every score asked for.
  head -1 "$TSV" | grep -q chroma_db || sed -i '1s/$/\tchroma_db/' "$TSV"
  head -1 "$TSV" | grep -q text_c_db || sed -i '1s/$/\ttext_y_db\ttext_c_db/' "$TSV"
fi

in_set() { case " $SETS " in *" $1 "*) return 0;; esac; return 1; }

# Bitrate for the VBR rows, from bits per pixel, so the same row means the same thing at any
# resolution. 0.12 bpp is ~36 Mbps at 3440x1440x60, close to what cqp26 spends there.
FPS=$(python -c "print(round($FRAMES/$DUR))")
kbps_for() { python -c "print(int($1*$RW*$RH*$FPS/1000))"; }

score() {   # score <distorted> -> "mean|low1|chroma_db"
  local d="$1" json="$OUT/_vmaf.json"
  rm -f "$json"
  # log_path must be RELATIVE: a Windows drive colon is parsed as ffmpeg's filter-option
  # separator and you silently get no log. A downscaled encode is scaled back to reference
  # resolution first, or its resolution loss would be invisible to VMAF. The distorted side is
  # also brought to the reference's pixel format - 4:2:0 upsampled to 4:4:4 with the same
  # bicubic for every row - so chroma is compared at the reference's colour resolution.
  # -v info, because ssim prints its summary at that level.
  ( cd "$OUT" && ffmpeg -nostdin -hide_banner -v info -i "$d" -i "$REF" \
      -lavfi "[0:v]scale=$RW:$RH:flags=bicubic,format=$RPF,setsar=1,split[d1][d2];[1:v]split[r1][r2];[d1][r1]libvmaf=log_fmt=json:log_path=_vmaf.json:n_threads=${VMAF_THREADS:-$(nproc)}[o1];[d2][r2]ssim[o2]" \
      -map "[o1]" -map "[o2]" -f null - 2>"$OUT/_vmaf.err" )
  python - "$json" "$OUT/_vmaf.err" <<'PY'
import json,math,re,sys
def chroma():
    # ssim's summary: "SSIM Y:0.98 (17.3) U:0.99 (20.1) V:0.99 (20.4) All:..."
    try:
        m=re.search(r"SSIM Y:\S+ \(\S+\) U:([0-9.]+) \(\S+\) V:([0-9.]+)", open(sys.argv[2]).read())
        u,v=float(m.group(1)),float(m.group(2))
        return "%.3f" % (-10*math.log10(max(1e-10, 1-(u+v)/2)))
    except Exception:
        return "NA"
try:
    d=json.load(open(sys.argv[1]))
except Exception:
    # Say why, or a run of NA rows looks like bad encodes rather than a broken scorer.
    try: why=next((l.strip() for l in open(sys.argv[2]) if "rror" in l), "no VMAF log written")
    except Exception: why="no VMAF log written"
    print("    vmaf failed: " + why[:120], file=sys.stderr)
    print("NA|NA|" + chroma()); sys.exit()
vals=[f["metrics"]["vmaf"] for f in d.get("frames",[]) if "vmaf" in f.get("metrics",{})]
mean=d.get("pooled_metrics",{}).get("vmaf",{}).get("mean")
if mean is None and vals: mean=sum(vals)/len(vals)
vals.sort()
low1=vals[max(0,int(len(vals)*0.01))] if vals else None
f=lambda x: "NA" if x is None else "%.3f"%x
print(f"{f(mean)}|{f(low1)}|{chroma()}")
PY
}

score_text() {   # score_text <distorted> -> "text_y_db|text_c_db", or "NA|NA" without TEXT_CROP
  local d="$1"
  if [ -z "$TEXT_CROP" ]; then echo "NA|NA"; return; fi
  # Same preparation as score(): back to reference size and pixel format, so 4:2:0 is
  # upsampled identically for every row, and only then cropped, on both sides alike.
  ffmpeg -nostdin -hide_banner -v info -i "$d" -i "$REF" \
    -lavfi "[0:v]scale=$RW:$RH:flags=bicubic,format=$RPF,setsar=1,crop=$TEXT_CROP[d];[1:v]crop=$TEXT_CROP[r];[d][r]ssim" \
    -f null - 2>"$OUT/_text.err"
  python - "$OUT/_text.err" <<'PY'
import math,re,sys
db=lambda s: "%.3f" % (-10*math.log10(max(1e-10, 1-s)))
try:
    m=re.search(r"SSIM Y:([0-9.]+) \(\S+\) U:([0-9.]+) \(\S+\) V:([0-9.]+)", open(sys.argv[1]).read())
    y,u,v=(float(m.group(i)) for i in (1,2,3))
    print(f"{db(y)}|{db((u+v)/2)}")
except Exception:
    print("    text score failed", file=sys.stderr)
    print("NA|NA")
PY
}

run() {   # run <label> <qp-label> <ffmpeg args...>
  local label="$1" qp="$2"; shift 2
  local ah; ah=$(printf '%s\0' "$@" | md5sum | cut -c1-12)

  local slug; slug=$(echo "${label}_${qp}" | tr -cd 'A-Za-z0-9_')
  local out="$OUT/$slug.mkv"

  # Reused only if the encoder arguments match and the row has every score; a TIMEOUT is
  # kept too, since redoing it would only time out again. A row that lacks only the text
  # score, and whose encode is still on disk, gets that score added without re-encoding.
  # Anything else is redone, and its old row removed so the TSV never holds two answers.
  local state
  state=$(awk -F'\t' -v l="$label" -v q="$qp" -v a="$ah" -v t="$TEXT_CROP" '
    NR>1 && $1==l && $2==q && $9==a {
      if ($3=="TIMEOUT") { s="done"; next }
      if ($5 ~ /^[0-9.]+$/ && $10 ~ /^[0-9.]+$/) s = (t=="" || $11 ~ /^[0-9.]+$/) ? "done" : "text"
    }
    END { print s }' "$TSV")
  if [ "$state" = "done" ]; then
    printf "  %-24s %-6s (already done, skipped)\n" "$label" "$qp" >&2
    return
  fi
  if [ "$state" = "text" ] && [ -s "$out" ]; then
    local ts ty tc
    ts=$(score_text "$out"); ty="${ts%%|*}"; tc="${ts##*|}"
    awk -F'\t' -v OFS='\t' -v l="$label" -v q="$qp" -v ty="$ty" -v tc="$tc" '
      NR>1 && $1==l && $2==q { NF=10; $11=ty; $12=tc } { print }' "$TSV" > "$TSV.tmp" && mv "$TSV.tmp" "$TSV"
    printf "  %-24s %-6s text added: luma=%-7s chroma=%-7s\n" "$label" "$qp" "$ty" "$tc" >&2
    return
  fi
  awk -F'\t' -v l="$label" -v q="$qp" 'NR==1 || !($1==l && $2==q)' "$TSV" > "$TSV.tmp" && mv "$TSV.tmp" "$TSV"
  rm -f "$out"

  local log rc
  log=$(timeout "$TIMEOUT_S" ffmpeg -nostdin -hide_banner -benchmark -y -i "$REF" -an "$@" "$out" 2>&1)
  rc=$?
  if [ "$rc" = "124" ]; then
    printf "  %-24s %-6s TIMEOUT after %ss - too slow to be usable\n" "$label" "$qp" "$TIMEOUT_S" >&2
    printf "%s\t%s\tTIMEOUT\tNA\tNA\tNA\tNA\tNA\t%s\tNA\tNA\tNA\n" "$label" "$qp" "$ah" >> "$TSV"
    rm -f "$out"
    return
  fi
  if [ ! -s "$out" ]; then
    printf "  %-24s %-6s FAILED: %s\n" "$label" "$qp" \
      "$(echo "$log" | grep -iE 'error|failed' | head -1 | cut -c1-64)" >&2
    return
  fi

  local utime stime rtime cpu size kbps sc vmaf low1 cdb ts ty tc fps mb calc
  utime=$(echo "$log" | grep -o 'utime=[0-9.]*' | tail -1 | cut -d= -f2)
  stime=$(echo "$log" | grep -o 'stime=[0-9.]*' | tail -1 | cut -d= -f2)
  rtime=$(echo "$log" | grep -o 'rtime=[0-9.]*' | tail -1 | cut -d= -f2)
  size=$(stat -c%s "$out")

  sc=$(score "$out"); vmaf="${sc%%|*}"; cdb="${sc##*|}"; low1="${sc#*|}"; low1="${low1%%|*}"
  ts=$(score_text "$out"); ty="${ts%%|*}"; tc="${ts##*|}"

  calc=$(python "$(dirname "$0")/calc.py" "${utime:-0}" "${stime:-0}" "${rtime:-1}" "$size" "$DUR" "$FRAMES")
  cpu=$(echo "$calc" | cut -d' ' -f1)
  kbps=$(echo "$calc" | cut -d' ' -f2)
  fps=$(echo "$calc" | cut -d' ' -f3)
  mb=$(echo "$calc" | cut -d' ' -f4)

  printf "%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\t%s\n" \
    "$label" "$qp" "$mb" "$kbps" "$vmaf" "$low1" "$fps" "$cpu" "$ah" "$cdb" "$ty" "$tc" >> "$TSV"
  printf "  %-24s %-6s %7s MB %7s kbps  vmaf=%-8s low1=%-8s chroma=%-7s text=%s/%s %6s fps\n" \
    "$label" "$qp" "$mb" "$kbps" "$vmaf" "$low1" "$cdb" "$ty" "$tc" "$fps" >&2
}

# ============================================================================ AMF H.264
# -usage high_quality measured 9 fps at 1080p versus 177 fps for transcoding, a 19x
# collapse, so every AMF row stays on transcoding. QVBR runs 25-60 fps at 1080p, already
# marginal for live 60fps and hopeless at 3440x1440 - and because VBAQ requires a non-CQP
# mode, VBAQ is unavailable for live capture. CQP is therefore the only viable family;
# one QVBR row is kept purely for the record.

AMF=(-c:v h264_amf -usage transcoding -quality quality)

if in_set h264; then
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
fi

# ============================================================================= AMF HEVC
# The baseline: what the wgc (26) and wgc_small (30) profiles run.
#
# Every HEVC row is handed the same frames the recorder hands it: full-range BT.709 NV12,
# tagged as such. Left to ffmpeg's automatic conversion, a full-range 4:4:4 reference was
# squeezed to studio range on the way in while staying full range in the scorer, and VMAF
# fell to ~70 for a mismatch in levels rather than anything the encoder did. The chroma
# group below swaps only the filter name in this chain.
nv12_prep() { echo "scale=flags=$1+accurate_rnd:out_range=full:out_color_matrix=bt709,format=nv12,setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=pc"; }
HEVC=(-vf "$(nv12_prep bicubic)" -c:v hevc_amf -usage transcoding -quality quality)
HEVC_ENC=(-c:v hevc_amf -usage transcoding -quality quality)

if in_set hevc; then
  for q in 20 22 24 26 28 30; do
    run "amf-hevc-cqp" "$q" "${HEVC[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 0 -g 120
  done
fi

# ===================================================== AMF HEVC, untried rate control
# Everything here is accepted by hevc_amf on the 6950 XT with FFmpeg 8.1 - including qvbr,
# which older notes record as failing to initialise. -bf is accepted too, but ignored: the
# output is byte-identical to -bf 0. VBAQ and preanalysis only act under a mode that varies
# the bitrate, which is what the earlier CQP-only measurements could not see.
#
# Watch enc_fps: the h264 QVBR row was too slow for live capture, and a mode that wins on
# size but cannot hold the capture rate at full resolution is no use to the recorder.
if in_set hevc-rc; then
  # A lower QP on the keyframes, which every later frame of the GOP predicts from.
  for q in 22 26 30; do
    run "amf-hevc-cqp-i2" "$q" "${HEVC[@]}" -rc cqp -qp_i $((q - 2)) -qp_p "$q" -bf 0 -g 120
  done
  # Keyframes every 4s instead of 2. Seeking and cutting snap to 4s steps in exchange.
  for q in 22 26 30; do
    run "amf-hevc-cqp-g240" "$q" "${HEVC[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 0 -g 240
  done
  # Both together: fewer keyframes leave room to make each one better.
  for q in 22 26 30; do
    run "amf-hevc-cqp-g240-i2" "$q" "${HEVC[@]}" -rc cqp -qp_i $((q - 2)) -qp_p "$q" -bf 0 -g 240
  done
  run "amf-hevc-cqp-hmqb" 26 "${HEVC[@]}" -rc cqp -qp_i 26 -qp_p 26 -bf 0 -g 120 \
      -high_motion_quality_boost_enable 1

  # VBAQ under vbr_peak, labelled by bits per pixel; maxrate is twice the target.
  for bpp in 0.08 0.12 0.18; do
    k=$(kbps_for "$bpp")
    run "amf-hevc-vbrpeak-vbaq" "$bpp" "${HEVC[@]}" -rc vbr_peak -b:v "${k}k" -maxrate "$((k * 2))k" \
        -vbaq 1 -g 120
  done
  # Not here, ruled out on speed before quality mattered: qvbr and hqvbr encode at 50-60 fps
  # on a 720p clip, a twelfth of cqp's ~600 on the same clip, so they cannot hold 60 fps live
  # at 3440x1440. Preanalysis fails Init() under hqvbr and never finished under vbr_peak.
fi

# ================================================================= 4:2:0 downsampling
# The recorder converts BGRA to NV12 with the driver's ID3D11VideoProcessor, whose chroma
# filter is the driver's choice. These rows ask whether the filter matters at all: the same
# hevc cqp26 encode, with chroma halved by filters from crudest to sharpest. If the spread in
# chroma_db is small, a better converter is not worth writing.
#
# amf-bgra hands AMF full-colour BGRA and lets AMF's own converter do it - which is what the
# recorder does today with capture.pixel_format: bgra, at 2.7x the bus bytes of nv12.
if in_set chroma; then
  for f in neighbor bilinear bicubic lanczos area; do
    run "chroma-sws-$f" 26 -vf "$(nv12_prep "$f")" \
        "${HEVC_ENC[@]}" -rc cqp -qp_i 26 -qp_p 26 -bf 0 -g 120
  done
  run "chroma-amf-bgra" 26 \
      -vf "format=bgra,setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=pc" \
      "${HEVC_ENC[@]}" -rc cqp -qp_i 26 -qp_p 26 -bf 0 -g 120
fi

# ================================================================================== x264
# x264 is what the wgc_desktop profile runs, veryfast crf23 4:4:4: the point the GPU profiles are
# trying to get close to. Its 4:2:0 twin at the same crf separates what 4:4:4 buys from what
# x264 itself does. x264-full adds the slower presets, which are already in the engineering
# notes and too CPU-heavy to record a game with.
if in_set x264; then
  for q in 20 23 26; do
    run "x264-veryfast-444" "$q" -c:v libx264 -preset veryfast -crf "$q" -g 120 -pix_fmt yuv444p
  done
  run "x264-veryfast" 23 -c:v libx264 -preset veryfast -crf 23 -g 120 -pix_fmt yuv420p
fi
if in_set x264-full; then
  for q in 20 24 28; do
    run "x264-veryfast" "$q" -c:v libx264 -preset veryfast -crf "$q" -g 120 -pix_fmt yuv420p
  done
  for q in 20 24 28; do
    run "x264-medium" "$q" -c:v libx264 -preset medium -crf "$q" -g 120 -pix_fmt yuv420p
  done
  run "x264-slow" 24 -c:v libx264 -preset slow -crf 24 -g 120 -pix_fmt yuv420p
fi

# ================================================================================== x265
if in_set x265; then
  for q in 22 26 30; do
    run "x265-fast" "$q" -c:v libx265 -preset fast -crf "$q" -g 120 -pix_fmt yuv420p
  done
  run "x265-medium" 26 -c:v libx265 -preset medium -crf 26 -g 120 -pix_fmt yuv420p
fi

# ==================================================== half resolution (the OBS approach)
# PD2 upscales 2D sprite art, so a large share of pixels carry no real detail and halving
# resolution may cost less here than it would for native-resolution content.
if in_set half; then
  HALF_W=$((RW / 2)); HALF_H=$((RH / 2))
  SCALE="scale=$HALF_W:$HALF_H:flags=bicubic"
  for q in 18 22; do
    run "amf-half-cqp-bf3" "$q" -vf "$SCALE" "${AMF[@]}" -rc cqp -qp_i "$q" -qp_p "$q" -bf 3 -g 120
  done
  run "x264-half-medium" 20 -vf "$SCALE" -c:v libx264 -preset medium -crf 20 -g 120 -pix_fmt yuv420p
fi

echo >&2
echo "results: $TSV" >&2
