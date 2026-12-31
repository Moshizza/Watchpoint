#!/usr/bin/env python3
"""Finds dead links in the Markdown files of the repository: relative links to files, and anchors of headings.

  links.py        every tracked Markdown file; exit 1 when a link leads nowhere

Nothing is asked from the network: addresses with a scheme (https:, mailto:) are not looked at. Standard library only.
"""

import html
import pathlib
import posixpath
import re
import subprocess
import sys
import urllib.parse

ROOT = pathlib.Path(__file__).resolve().parents[2]

FENCE = re.compile(r"^(?:\s|>|[-*+] )*(`{3,}|~{3,})(.*)$")
CODE = re.compile(r"(?<!`)(`+)(?!`)(?:(?!\n\s*\n).)+?(?<!`)\1(?!`)", re.S)  # Never over an empty line.
COMMENT = re.compile(r"<!--.*?-->", re.S)
HEADING = re.compile(r"^ {0,3}#{1,6}\s+(.*?)(?:\s+#+)?\s*$")
TARGET = r"(?:<([^<>\n]*)>|((?:[^\s()\\]|\\.|\([^\s()]*\))+))"
INLINE = re.compile(rf"\]\(\s*{TARGET}(?:\s+(?:\"[^\"]*\"|'[^']*'|\([^()]*\)))?\s*\)")
REFERENCE = re.compile(rf"^ {{0,3}}\[(?!\^)[^\]\n]+\]:\s*{TARGET}", re.M)
TAG = re.compile(r"<(?:a|img)\b[^>]*?\b(?:href|src)\s*=\s*[\"']([^\"']*)[\"']", re.I)
ANCHOR = re.compile(r"<[a-z]\w*\b[^>]*?\b(?:id|name)\s*=\s*[\"']([^\"']+)[\"']", re.I)


def blank(match):
    """As many lines as before, without their text: line numbers stay right."""
    return "\n" * match[0].count("\n")


def without_fences(text):
    """The text with the lines of fenced code blocks emptied."""
    lines, fence = [], None
    for line in text.splitlines():
        match = FENCE.match(line)
        if fence:
            if match and match[1].startswith(fence) and not match[2].strip():
                fence = None
            line = ""
        elif match and "`" not in match[2]:
            fence, line = match[1], ""
        lines.append(line)
    return "\n".join(lines)


def slug(heading):
    """The anchor GitHub gives a heading."""
    text = re.sub(r"!?\[([^\]]*)\]\([^)]*\)", r"\1", heading)
    parts = re.split(r"(`+[^`]*`+)", text)  # Markup inside code is text.
    text = "".join(p.strip("`") if p.startswith("`") else html.unescape(re.sub(r"<[^>]+>|\*|(?<!\w)_+|_+(?!\w)", "", p)) for p in parts)
    return re.sub(r"[^\w\- ]", "", text.strip().lower()).replace(" ", "-")


def anchors(text):
    """Every anchor of a Markdown file; the second heading of the same name gets -1."""
    text = COMMENT.sub(blank, without_fences(text))
    found = set(ANCHOR.findall(CODE.sub(blank, text)))
    seen = {}
    for line in text.splitlines():
        if match := HEADING.match(line):
            name = base = slug(match[1])
            while name in seen:
                seen[base] += 1
                name = f"{base}-{seen[base]}"
            seen[name] = 0
    return found | seen.keys()


def links(text):
    """(line, target) of every link and picture outside code."""
    text = CODE.sub(blank, COMMENT.sub(blank, without_fences(text)))
    for pattern in (INLINE, REFERENCE, TAG):
        for match in pattern.finditer(text):
            target = next((group for group in match.groups() if group is not None), "")
            yield text.count("\n", 0, match.start()) + 1, re.sub(r"\\([^\w\s])", r"\1", html.unescape(target))


def dead(files, read):
    """A message for every dead link. files: the path of every file, read: path → text."""
    folders = {"."}
    for path in files:
        while (path := posixpath.dirname(path)) and path not in folders:
            folders.add(path)
    known = {}
    for source in sorted(f for f in files if f.endswith(".md")):
        for line, target in sorted(links(read(source))):
            if re.match(r"[a-z][a-z0-9+.-]*:|//", target, re.I):
                continue
            path, _, anchor = target.partition("#")
            path, anchor = urllib.parse.unquote(path), urllib.parse.unquote(anchor)
            where = posixpath.normpath(path.lstrip("/") if path.startswith("/") else posixpath.join(posixpath.dirname(source), path)) if path else source
            if where not in files and where not in folders:
                yield f"::error file={source},line={line}::{target}: there is no {where}"
            elif anchor and where.endswith(".md"):
                if where not in known:
                    known[where] = anchors(read(where))
                if anchor not in known[where]:
                    yield f"::error file={source},line={line}::{target}: {where} has no heading #{anchor}"


def main():
    listed = subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True, text=True).stdout.split("\0")
    files = {f for f in listed if f and (ROOT / f).exists()}
    problems = list(dead(files, lambda path: (ROOT / path).read_text(encoding="utf-8")))
    print("\n".join(problems) if problems else f"{sum(f.endswith('.md') for f in files)} Markdown files: no dead link.")
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    main()
