import json
import sys
from itertools import chain


def reject_external_file(*_):
    raise OSError("External media references are unsupported.")


def decode(request):
    import av

    with open(request["input"], "rb") as media, av.open(
        media, io_open=reject_external_file, options={"protocol_whitelist": ""}
    ) as source:
        track = next(iter(source.streams.audio), None)
        if track is None:
            return {"status": "invalid"}
        codec = track.codec_context.codec.canonical_name
        if request.get("requiredCodec") and codec != request["requiredCodec"]:
            return {"status": "invalid"}

        frames = source.decode(track)
        first = next(frames, None)
        if first is None:
            return {"status": "invalid"}

        sample_format = first.format.packed.name
        pcm = {"flt": "pcm_f32le", "dbl": "pcm_f64le", "s64": "pcm_s64le"}.get(sample_format)
        if pcm is None:
            pcm = "pcm_s16le" if first.format.bits <= 16 else "pcm_s32le"

        with av.open(request["output"], "w", format="wav") as target:
            output_track = target.add_stream(pcm, rate=first.sample_rate)
            output_track.codec_context.layout = first.layout
            for frame in chain((first,), frames):
                for packet in output_track.encode(frame):
                    target.mux(packet)
            for packet in output_track.encode():
                target.mux(packet)
        return {"status": "ok", "codec": codec, "container": source.format.name.split(",")[0]}


try:
    result = decode(json.load(sys.stdin))
except ModuleNotFoundError:
    result = {"status": "dependency"}
except Exception:
    result = {"status": "invalid"}

print(json.dumps(result))
