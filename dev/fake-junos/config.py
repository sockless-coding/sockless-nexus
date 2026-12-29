"""The configuration of the fake switch: what runs, what is being edited, the lock, and going back when nobody confirms.

Everything is a file in /state, so that all sessions see the same and a test can look and interfere:
  fail-NAME  the next operations with this name are refused
  drop-NAME  the session ends without an answer: drop-commit before anything happens, drop-after-commit after it did
  deadline   when an unconfirmed commit is taken back, in seconds since 1970
"""
import copy
import fcntl
import os
import time
import xml.etree.ElementTree as ET
from xml.sax.saxutils import escape

RUNNING, CANDIDATE, OLD, DEADLINE, LOCK = (f"/state/{n}" for n in ("running.xml", "candidate.xml", "old.xml", "deadline", "lock"))


class Refused(Exception):
    pass


def alive(pid):
    try:
        os.kill(int(pid), 0)
        return True
    except PermissionError:
        return True  # it belongs to someone else
    except (OSError, ValueError):
        return False


def text(path):
    with open(path, encoding="utf-8") as file:
        return file.read()


def write(path, value):
    with open(path + ".new", "w", encoding="utf-8") as file:
        file.write(value)
    os.replace(path + ".new", path)


def settle():
    """What the switch does by itself between two operations."""
    if not os.path.exists(RUNNING):
        write(RUNNING, text("/fake/running.xml"))
    if os.path.exists(DEADLINE) and time.time() > float(text(DEADLINE)):
        os.replace(OLD, RUNNING)
        os.remove(DEADLINE)
        write(CANDIDATE, text(RUNNING))
    if os.path.exists(LOCK) and not alive(text(LOCK)):
        os.remove(LOCK)
        write(CANDIDATE, text(RUNNING))
    if not os.path.exists(CANDIDATE):
        write(CANDIDATE, text(RUNNING))


def plain(element):
    result = ET.Element(element.tag.split("}")[-1], {k.split("}")[-1]: v for k, v in element.attrib.items()})
    result.text = (element.text or "").strip() or None
    result.extend(plain(child) for child in element)
    return result


def merge(target, change):
    for item in change:
        operation = item.attrib.pop("operation", "merge")
        key = item.findtext("name")
        found = [c for c in target if c.tag == item.tag and (key is None or (c.findtext("name") or "").strip() == key) and (item.tag != "members" or c.text == item.text)]
        if operation == "delete":
            if not found:
                raise Refused("statement not found")
            target.remove(found[0])
        elif operation == "replace" or not found:
            for old in found:
                target.remove(old)
            target.append(copy.deepcopy(item))
        elif len(item):
            merge(found[0], item)
        else:
            found[0].text = item.text


def commit(operation):
    if os.path.exists(DEADLINE):
        os.remove(DEADLINE)  # confirms the one before
    if operation.find("confirmed") is not None:
        write(OLD, text(RUNNING))
        write(DEADLINE, str(time.time() + int(operation.findtext("confirm-timeout") or 600)))
    if text(CANDIDATE) != text(RUNNING):
        write("/state/rollback-1.xml", text(RUNNING))
        write(RUNNING, text(CANDIDATE))


def answer(operation):
    """One session at a time. A session that just ended may still hold the lock for a moment."""
    for attempt in range(20):
        with open("/state/mutex", "a", encoding="utf-8") as mutex:
            fcntl.flock(mutex, fcntl.LOCK_EX)
            settle()
            taken = operation.tag.endswith("}lock") and os.path.exists(LOCK) and text(LOCK) != str(os.getpid())
            if not taken or attempt == 19:
                return carry_out(plain(operation))
        time.sleep(0.1)


def carry_out(operation):
    """None when it has nothing to do with the configuration."""
    name = operation.tag
    if os.path.exists(f"/state/fail-{name}"):
        raise Refused(f"{name} failed")
    if os.path.exists(f"/state/drop-{name}"):
        os._exit(1)
    with open("/state/log", "a", encoding="utf-8") as log:
        log.write(name + (" confirmed" if operation.find("confirmed") is not None else "") + "\n")

    if name == "get-config":
        return f"<data>{text(RUNNING)}</data>"
    if name == "get-configuration" and operation.get("format") == "text" and operation.get("database") == "committed":
        return f"<configuration-text>\n{escape(text('/fake/committed.txt'))}</configuration-text>"
    if name == "get-configuration":
        return f"<configuration-information><configuration-output>\n{'' if text(CANDIDATE) == text(RUNNING) else '[edit] changed'}\n</configuration-output></configuration-information>"
    if name == "lock":
        if os.path.exists(LOCK) and text(LOCK) != str(os.getpid()):
            raise Refused("configuration database locked by another session")
        write(LOCK, str(os.getpid()))
    elif name == "unlock":
        os.remove(LOCK)
    elif name == "discard-changes":
        write(CANDIDATE, text(RUNNING))
    elif name == "edit-config":
        candidate = ET.fromstring(text(CANDIDATE))
        merge(candidate, operation.find("config/configuration"))
        write(CANDIDATE, ET.tostring(candidate, encoding="unicode"))
    elif name == "load-configuration" and operation.get("rollback") == "1":
        write(CANDIDATE, text("/state/rollback-1.xml"))
    elif name == "commit":
        commit(operation)
        if os.path.exists("/state/drop-after-commit"):
            os._exit(1)
    elif name != "validate":
        return None
    return "<ok/>"
