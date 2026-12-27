"""Gives snmpd the rows of answers.txt, in the way of its pass_persist. The file is read each time, so a test can replace it."""
import sys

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
    row = next((r for r in rows() if (r[0] == asked if line == "get" else r[0] > asked)), None)
    print("NONE" if row is None else "\n".join(row[1:]))
