"""Run the media tools and interpret their output for an already owned job."""

import json
import re
import stat
import subprocess
from contextlib import AbstractContextManager
from dataclasses import dataclass
from pathlib import Path
from typing import Callable


PROGRESS_MARKER = "__VD_PROGRESS__:"
# yt-dlp interprets a bare identifier as a field name in --print.
TRANSFER_MARKER = "[__VD_TRANSFER__]"
FILE_MARKER = "__VD_FILE__:"
REMOTE_PLAN_MARKER = "__VD_REMOTE_PLAN__:"
COLLECTION_ERROR = "Сервер принимает только ссылки на отдельные видео."
REMOTE_STEM_UTF16_BYTES = 320
MEDIA_FORMATS = (
    "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,mpegts,avi,flv,asf,mp3,wav,ogg,"
    "aac,mpeg,flac,aiff,ac3,eac3,m4v"
)
MEDIA_EXTENSIONS = frozenset(
    "mov mp4 m4a m4v 3gp 3g2 mj2 mkv mka webm ts m2t m2ts avi flv f4v asf wmv wma mp3 "
    "wav ogg ogv oga opus aac mpeg mpg vob f4a adts flac aiff aif ac3 eac3".split()
)


class DownloadError(Exception):
    pass


@dataclass(frozen=True)
class RemoteOptions:
    quality: str
    container: str
    video_codec: str
    embed_metadata: bool
    embed_chapters: bool

    def arguments(self) -> list[str]:
        height = "" if self.quality == "Best" else f"[height<={self.quality}]"
        codec = {"H264": "avc1", "VP9": "vp9", "AV1": "av01"}.get(self.video_codec)
        generic = f"bv*{height}+ba/b{height}"
        preferred = f"[vcodec^={codec}]" if codec else ""
        selector = f"bv*{height}{preferred}+ba/b{height}{preferred}/{generic}" if codec else generic
        args = ["-f", selector]
        if self.container != "Auto":
            container = self.container.lower()
            args.extend(("--merge-output-format", container, "--remux-video", container))
        if self.embed_metadata:
            args.append("--embed-metadata")
        if self.embed_chapters:
            args.append("--embed-chapters")
        return args


def engine_error(line: str, transfer_started: bool) -> str:
    line = line.casefold()
    if "no space left on device" in line:
        return "На сервере закончилось место."
    if "http error 403" in line:
        target = "медиафайла" if transfer_started else "данных о видео"
        return f"Источник отклонил запрос {target} (HTTP 403)."
    if 'impersonate target "chrome" is not available' in line:
        return "В сборке yt-dlp недоступен сетевой профиль Chrome."
    if "http error 429" in line:
        return "Источник ограничил частоту запросов (HTTP 429)."
    if "unsupported url" in line:
        return "Этот источник или тип ссылки не поддерживается."
    if "sign in" in line or "private video" in line:
        return "Источник требует авторизацию."
    return "Не удалось скачать видео. Проверьте ссылку и доступность источника."


def download_title(value: object) -> str:
    if not isinstance(value, str):
        return "Видео"
    title = re.sub(r'[\x00-\x1f\x7f-\x9f<>:"/\\|?*\ud800-\udfff\u202a-\u202e\u2066-\u2069]', "_", value)
    title = title[:120].encode("utf-8")[:220].decode("utf-8", errors="ignore").strip(" .") or "Видео"
    if re.fullmatch(r"(?i)(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])", title.partition(".")[0]):
        title = f"_{title}"
    return title


StartChild = Callable[[list[str]], AbstractContextManager[subprocess.Popen[str]]]


class MediaRunner:
    def __init__(self, yt_dlp: str, ffprobe: str):
        self._yt_dlp = yt_dlp
        self._ffprobe = ffprobe

    def download_verified(self, url: str, stage: Path, options: RemoteOptions | None,
                          child: StartChild, report_progress: Callable[[int], None]) -> tuple[Path, str, str]:
        path, title, filename = self._download(url, stage, options, child, report_progress)
        self._verify_media(path, child)
        return path, title, filename

    def _download(self, url: str, stage: Path, options: RemoteOptions | None,
                  child: StartChild, report_progress: Callable[[int], None]) -> tuple[Path, str, str]:
        command = [
            self._yt_dlp, "--ignore-config", "--no-plugin-dirs", "--no-cache-dir",
            "--impersonate", "chrome",
            "--no-playlist", "--playlist-items", "1", "--no-overwrites", "--no-simulate",
            "--socket-timeout", "20", "--retries", "3", "--fragment-retries", "3",
            "--encoding", "utf-8", "--no-colors", "--newline", "--progress", "--progress-delta", "0.5",
            "--progress-template", f"download:{PROGRESS_MARKER}%(progress._percent_str)s",
            "--print", f"before_dl:{TRANSFER_MARKER}",
            "--print", f"after_move:{FILE_MARKER}%(.{{filepath,title,id}})j",
            "--output", str(stage / "media.%(ext)s"),
        ]
        if options is not None:
            command.extend(("--print", f"before_dl:{REMOTE_PLAN_MARKER}%(.{{playlist_id,playlist,playlist_autonumber,n_entries}})j"))
            command.extend(options.arguments())
        command.extend(("--", url))
        outputs = []
        progress = None
        transfer_started = False
        checked_single_result = False
        last_error = ""
        with child(command) as process:
            for line in iter(lambda: process.stdout.readline(64 * 1024), ""):
                if line.startswith(PROGRESS_MARKER):
                    percent = re.fullmatch(r"\s*(\d{1,3})(?:\.\d+)?%\s*", line[len(PROGRESS_MARKER):])
                    if percent:
                        current = min(99, int(percent[1]))
                        if current != progress:
                            report_progress(current)
                            progress = current
                elif line.rstrip("\r\n") == TRANSFER_MARKER:
                    transfer_started = True
                elif options is not None and line.startswith(REMOTE_PLAN_MARKER):
                    try:
                        plan = json.loads(line[len(REMOTE_PLAN_MARKER):])
                    except ValueError:
                        plan = None
                    if not isinstance(plan, dict):
                        raise DownloadError("Не удалось подтвердить, что ссылка ведёт на отдельное видео.")
                    if any(plan.get(key) not in (None, "", "NA")
                           for key in ("playlist_id", "playlist", "playlist_autonumber", "n_entries")):
                        raise DownloadError(COLLECTION_ERROR)
                    checked_single_result = True
                elif line.startswith(FILE_MARKER):
                    if outputs:
                        raise DownloadError("Движок вернул больше одного файла для этой ссылки.")
                    try:
                        outputs.append(json.loads(line[len(FILE_MARKER):]))
                    except ValueError:
                        raise DownloadError("Движок вернул неверное имя файла.") from None
                elif line.startswith(("ERROR:", "yt_dlp.utils.YoutubeDLError:")):
                    last_error = line
            if process.wait() != 0:
                raise DownloadError(engine_error(last_error, transfer_started))

        if options is not None and not checked_single_result:
            raise DownloadError("Не удалось подтвердить, что ссылка ведёт на отдельное видео.")

        output = outputs[0] if outputs else None
        if not isinstance(output, dict) or not isinstance(output.get("filepath"), str):
            raise DownloadError("Движок не вернул готовый медиафайл.")
        path = Path(output["filepath"])
        if path.parent != stage or path.stem != "media":
            raise DownloadError("Движок вернул неверный путь к медиафайлу.")
        if path.suffix[1:].lower() not in MEDIA_EXTENSIONS:
            raise DownloadError("Расширение результата не соответствует поддерживаемому медиафайлу.")
        if not stat.S_ISREG(path.lstat().st_mode):
            raise DownloadError("Движок не вернул обычный медиафайл.")
        title = download_title(output.get("title"))
        if options is None:
            filename = title + path.suffix
        else:
            source_id = download_title(output.get("id") or "NA").encode("utf-16-le")[:128].decode("utf-16-le", "ignore")
            id_suffix = f" [{source_id}]"
            title_bytes = REMOTE_STEM_UTF16_BYTES - len(id_suffix.encode("utf-16-le"))
            filename_title = title.encode("utf-16-le")[:title_bytes].decode("utf-16-le", "ignore").rstrip()
            filename = f"{filename_title}{id_suffix}{path.suffix}"
        return path, title, filename

    def _verify_media(self, path: Path, child: StartChild) -> None:
        command = [
            self._ffprobe, "-v", "error", "-protocol_whitelist", "file", "-format_whitelist", MEDIA_FORMATS,
            "-read_intervals", "%+#32", "-show_packets", "-show_streams",
            "-show_entries", "stream=index,codec_type:stream_disposition=attached_pic:packet=stream_index",
            "-of", "json", "-i", str(path),
        ]
        try:
            with child(command) as process:
                output, _ = process.communicate(timeout=30)
                if process.returncode == 0:
                    media = json.loads(output)
                    playable = {
                        stream["index"] for stream in media.get("streams", [])
                        if stream.get("codec_type") in ("audio", "video")
                        and not stream.get("disposition", {}).get("attached_pic")
                    }
                    if any(packet.get("stream_index") in playable for packet in media.get("packets", [])):
                        return
        except (subprocess.TimeoutExpired, ValueError):
            pass
        raise DownloadError("Сервер не смог подтвердить, что файл содержит воспроизводимое медиа.")
