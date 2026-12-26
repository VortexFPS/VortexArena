#!/usr/bin/env python3
"""Publish a release, or add the files that an existing release still lacks.

GitHub often has no free Mac, so a release can go out without its macOS download. Re-running the failed jobs of that
run brings this step here a second time, with the same files plus the macOS ones.

  no release yet     create it with every file in --dir.
  release exists     add the missing zips, then replace the checksums, latest.json and its signature.

A published zip is never replaced: launchers already have its checksum. If one differs from ours, or we lack one that
is published, this is another build of the same version. Nothing is changed then, and a new version is needed.

Usage: publish-release.py --tag v0.2.0 --repo OWNER/NAME --dir final --title TEXT --notes-file FILE
"""

import argparse
import hashlib
import json
import os
import subprocess
import sys


def gh(*args):
    return subprocess.run(["gh", *args], check=True, stdout=subprocess.PIPE, text=True).stdout


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(1 << 20):
            digest.update(chunk)
    return "sha256:" + digest.hexdigest()


def find_release(repo, tag):
    """The published release for this tag, or None. A failed request raises: it must not look like 'none yet'."""
    found = json.loads(gh("release", "list", "--repo", repo, "--limit", "1000", "--json", "tagName,isDraft"))
    if not any(r["tagName"] == tag and not r["isDraft"] for r in found):
        return None
    return json.loads(gh("release", "view", tag, "--repo", repo, "--json", "assets"))


def plan(ours, published):
    """What to upload, as (zips, other files). Both arguments map a file name to its checksum."""
    for name, digest in published.items():
        if name.endswith(".zip") and ours.get(name) != digest:
            what = "is not in this build" if name not in ours else "differs from the one in this build"
            raise SystemExit(f"::error::{name} is already published and {what}. "
                             "Nothing was changed. Release a new version instead.")
    changed = sorted(name for name, digest in ours.items() if published.get(name) != digest)
    return [n for n in changed if n.endswith(".zip")], [n for n in changed if not n.endswith(".zip")]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ("tag", "repo", "dir", "title", "notes-file"):
        ap.add_argument("--" + name, required=True)
    args = ap.parse_args()

    names = sorted(os.listdir(args.dir))
    paths = {name: os.path.join(args.dir, name) for name in names}
    if not names:
        raise SystemExit(f"::error::{args.dir} is empty")

    release = find_release(args.repo, args.tag)
    if release is None:
        # gh uploads everything to a draft and publishes it last, so nobody sees a half-filled release. A version with
        # a suffix (-alpha, -beta.2, -rc1) is a prerelease and never becomes "latest".
        prerelease = ["--prerelease"] if "-" in args.tag else []
        gh("release", "create", args.tag, *paths.values(), "--repo", args.repo, "--verify-tag",
           "--title", args.title, "--notes-file", args.notes_file, "--generate-notes", *prerelease)
        print(f"published {args.tag} with {len(names)} files")
        return

    zips, others = plan({name: sha256(path) for name, path in paths.items()},
                        {a["name"]: a["digest"] for a in release["assets"]})
    # Zips first, so that latest.json never names a file that is not there yet. No --clobber on them.
    if zips:
        gh("release", "upload", args.tag, *(paths[n] for n in zips), "--repo", args.repo)
    if others:
        gh("release", "upload", args.tag, *(paths[n] for n in others), "--repo", args.repo, "--clobber")
    print(f"{args.tag} was already published. Added: {', '.join(zips) or 'nothing'}. "
          f"Replaced or added: {', '.join(others) or 'nothing'}.")


if __name__ == "__main__":
    main()
