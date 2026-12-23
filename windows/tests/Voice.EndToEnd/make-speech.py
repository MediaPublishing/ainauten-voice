"""Creates synthetic speech for the model check. Usage: make-speech.py <output folder>. Needs piper-tts."""
import pathlib
import subprocess
import sys

target = pathlib.Path(sys.argv[1])
target.mkdir(parents=True, exist_ok=True)
rows = [line.split("|") for line in pathlib.Path(__file__).with_name("speech.txt").read_text(encoding="utf-8").splitlines()]
for voice in {row[1] for row in rows}:
    subprocess.run([sys.executable, "-m", "piper.download_voices", "--download-dir", target, voice], check=True)
for name, voice, text in rows:
    subprocess.run([sys.executable, "-m", "piper", "--data-dir", target, "-m", voice, "-f", target / f"{name}.wav", "--", text], check=True)
