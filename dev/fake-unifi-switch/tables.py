"""Gives snmpd the rows of answers.txt, in the way of its pass_persist. The file is read each time, so a test can replace it.

With slow.txt, which holds a number and seconds ("1.3.6.1|3"), it takes that long to answer a question for exactly that number.
"""
import os
import sys
import time

below = sys.argv[1] + "."


def number(oid):
    return [int(part) for part in oid.strip(".").split(".")]


def rows():
    with open("/srv/answers.txt", encoding="utf-8") as file:
        found = [line.rstrip("\n").split("|") for line in file if line.startswith(below)]
    return sorted((number(oid), oid, kind, value) for oid, kind, value in found)


while line := sys.stdin.readline().strip():
    if line == "PING":
        print("PONG")
        continue
    asked = number(sys.stdin.readline().strip())
    if os.path.exists("/srv/slow.txt"):
        with open("/srv/slow.txt", encoding="utf-8") as file:
            slow, seconds = file.read().strip().split("|")
        if number(slow) == asked:
            time.sleep(float(seconds))
    row = next((r for r in rows() if (r[0] == asked if line == "get" else r[0] > asked)), None)
    print("NONE" if row is None else "\n".join(row[1:]))
