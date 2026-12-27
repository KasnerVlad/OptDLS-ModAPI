"""Build isolated Unity players and run SIM_TEST with immutable run directories."""
from pathlib import Path
import argparse
import hashlib
import os
import re
import shutil
import subprocess

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def manifest(out, directory, names=(".",)):
    with out.open("x", encoding="utf8", newline="\n") as stream:
        for name in names:
            for file in sorted((directory / name).rglob("*")):
                if file.is_file():
                    with file.open("rb") as src:
                        digest = hashlib.file_digest(src, "sha256").hexdigest()
                    print(digest, file.relative_to(directory).as_posix(), file=stream)


def launch(out, cmd, marker):
    log = out / "player.log"
    cmd = list(map(str, [*cmd, "-logFile", log]))
    (out / "command.txt").write_text(subprocess.list2cmdline(cmd), encoding="utf8")
    result = subprocess.run(cmd, cwd=ROOT, creationflags=subprocess.CREATE_NO_WINDOW)
    (out / "exit.txt").write_text(str(result.returncode))
    result.check_returncode()
    if marker not in log.read_text(encoding="utf8", errors="replace"):
        raise RuntimeError(f"Missing {marker} in {log}")
    print(out.name, "OK", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", default="1.4.5.1")
    parser.add_argument("--unity", default=os.environ.get("UNITY", "D:/Unity/Versions/6000.3.22f1/Editor/Unity.exe"))
    parser.add_argument("mode", choices=["build", "release", "check", "pairs", "open"])
    parser.add_argument("tag")
    parser.add_argument("extra", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if not re.fullmatch(r"1\.4\.5\.[1-8]", args.version):
        parser.error("invalid version")
    base = HERE / args.version / "scratch"

    def directory(tag):
        if not re.fullmatch("[A-Za-z0-9_-]+", tag):
            parser.error("invalid tag")
        return base / tag

    def check(tag, build, keys):
        out = directory(tag)
        player = directory(build) / "project/Builds" / ("v" + args.version + "-test")
        out.mkdir(parents=True)
        manifest(out / "player.sha256", player)
        if (out / "player.sha256").read_bytes() != (directory(build) / "player.sha256").read_bytes():
            raise RuntimeError("Player changed")
        if args.mode == "open":
            source, = keys
            launch(out, [player / "OptDLS.exe", "-screen-fullscreen", "0", "-screen-width", "1280",
                         "-screen-height", "720", "-force-d3d11", "-frameTest", out, Path(source).resolve(),
                         "-frameChip", "32-bit ALU&Reg", "-openingOnly"], "OPENING_TEST_OK")
        else:
            launch(out, [player / "OptDLS.exe", "-batchmode", "-nographics", "-simTests", out, *keys], "SIM_TEST_OK")

    if args.mode in ("check", "open"):
        check(args.tag, args.extra[0], args.extra[1:])
        return
    if args.mode == "pairs":
        a, b, first, *keys = args.extra
        if first not in ("AB", "BA") or a == b:
            parser.error("pairs needs two distinct builds and AB or BA")
        for i in range(7):
            for side in (first if i % 2 == 0 else first[::-1]):
                check(f"{args.tag}-{i+1}-{side}", {"A": a, "B": b}[side], keys or ["-portBench145", "4097"])
        return
    tests = args.mode == "build"
    destination = ROOT / "Builds" / ("v" + args.version)
    if not tests and destination.exists():
        parser.error(f"Release already exists: {destination}")
    out = directory(args.tag)
    project = out / "project"
    project.mkdir(parents=True)
    names = ("Assets", "Packages", "ProjectSettings")
    for name in names:
        shutil.copytree(ROOT / name, project / name)
    manifest(out / "source.sha256", project, names)
    launch(out, [args.unity, "-batchmode", "-quit", "-projectPath", project,
                 "-executeMethod", "SimulationBuild.Versioned", "-simVersion", args.version,
                 *(["-simCheckBuild"] if tests else [])], "Exiting batchmode successfully")
    player = project / "Builds" / ("v" + args.version + ("-test" if tests else ""))
    manifest(out / "player.sha256", player)
    if not tests:
        shutil.copytree(player, destination)
        manifest(out / "release.sha256", destination)
        if (out / "release.sha256").read_bytes() != (out / "player.sha256").read_bytes():
            raise RuntimeError("Incomplete release")


if __name__ == "__main__":
    main()
