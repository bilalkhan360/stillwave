import json
import os
import sys
from concurrent.futures import ThreadPoolExecutor, wait
from contextlib import redirect_stderr, redirect_stdout
from importlib.metadata import version


PROVIDERS = (
    "KuwoMusicClient",
    "NeteaseMusicClient",
    "JamendoMusicClient",
    "WikimediaCommonsMusicClient",
)


def search(query):
    from musicdl.musicdl import MusicClient
    from musicdl.modules.utils import SongInfo

    options = {source: {"search_size_per_source": 6, "search_size_per_page": 6,
                        "max_retries": 1, "disable_print": True} for source in PROVIDERS}
    rules = {"WikimediaCommonsMusicClient": {"gsrsearch": query + " filetype:audio"}}
    client = MusicClient(
        music_sources=list(PROVIDERS),
        init_music_clients_cfg=options,
        requests_overrides={source: {"timeout": (3, 5)} for source in PROVIDERS},
        search_rules=rules,
    )

    # Use the provider's own playback responses for these catalog adapters.
    def empty_fallback(**_):
        return SongInfo()

    for source in ("KuwoMusicClient", "NeteaseMusicClient"):
        client.music_clients[source]._parsewiththirdpartapis = empty_fallback

    # Keep the results from providers that finish within the search window.
    executor = ThreadPoolExecutor(max_workers=len(PROVIDERS))
    jobs = {source: executor.submit(client.music_clients[source].search, keyword=query,
                                    request_overrides=client.requests_overrides[source],
                                    rule=client.search_rules[source]) for source in PROVIDERS}
    finished, _ = wait(jobs.values(), timeout=23)
    executor.shutdown(wait=False, cancel_futures=True)
    results = {source: future.result() for source, future in jobs.items()
               if future in finished and future.exception() is None}
    return [
        {"provider": provider, "id": str(song.identifier or ""), "title": song.song_name,
         "artist": song.singers, "album": song.album,
         "seconds": song.duration_s, "url": song.download_url if isinstance(song.download_url, str) else None,
         "extension": song.ext, "protocol": song.protocol,
         "codec": song.codec or (song.download_url_status or {}).get("codec")}
        for provider, songs in results.items()
        for song in songs
    ]


def main():
    try:
        if version("musicdl") != "2.14.2":
            return {"error": "Stillwave needs MusicDL 2.14.2 in its Python environment."}
        request = json.load(sys.stdin)
        return {"tracks": search(request["query"])}
    except ModuleNotFoundError:
        return {"error": "The MusicDL Python environment is incomplete. Reinstall MusicDL 2.14.2."}
    except Exception:
        return {"error": "MusicDL could not complete the search. Try again in a moment."}


output = sys.stdout
with open(os.devnull, "w", encoding="utf-8") as sink, redirect_stdout(sink), redirect_stderr(sink):
    print(json.dumps(main(), ensure_ascii=True), file=output, flush=True)
    # Outstanding network calls belong to this short-lived helper and have no state to commit.
    os._exit(0)
