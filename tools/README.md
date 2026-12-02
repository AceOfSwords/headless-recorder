# bench.sh

Codec shootout for the recorder. Encodes one reference clip many ways and scores each with
VMAF, so configs can be compared at equal *quality* rather than at equal settings.

## Make a reference

Must be lossless, must be 4:4:4, and must contain representative motion. A static desktop
compresses to almost nothing and tells you nothing. 4:4:4 because the `chroma_db` column
compares colour at the reference's resolution: against a 4:2:0 reference, the loss the GPU
profiles take from halving the colour has already happened in the reference and is invisible.

```
ffmpeg -f lavfi -i "ddagrab=output_idx=0:framerate=60" -t 20 \
  -vf "hwdownload,format=bgra,scale=out_range=full:out_color_matrix=bt709,format=yuv444p,setparams=colorspace=bt709:color_primaries=bt709:color_trc=bt709:range=pc" \
  -c:v libx264 -preset ultrafast -qp 0 D:/ref444.mkv
```

Lossless x264 at full resolution costs several cores while it runs, so record it somewhere a
hitch does not matter - standing in town with the UI open - rather than mid-fight. Include
text: UI, chat, tooltips. That is what the chroma rows are about.

## Run

```
bash tools/bench.sh D:/ref.mkv D:/benchout
```

Writes `results.tsv`. Read it by finding, for a target VMAF, which row has the smallest file.

## Gotchas already handled

- `log_path` for libvmaf must be RELATIVE. A Windows drive colon is parsed as ffmpeg's
  filter-option separator and you silently get no log and no score.
- `-nostdin` is required or ffmpeg blocks reading stdin inside a script. The recorder itself
  must NOT use it: graceful stop writes `q` to stdin.
- Encode fps is unreliable on short clips because AMF init overhead (~1s) dominates. Use a
  reference of 20s or more before trusting the fps column.
