"""One NETCONF session: says hello, then answers every question from a file with the name of the question."""
import os
import re
import sys
import xml.etree.ElementTree as ET

import config

END = b"]]>]]>"
BASE = "urn:ietf:params:xml:ns:netconf:base:1.0"
JUNOS = "http://xml.juniper.net/junos/12.3R1/junos"


def send(text):
    sys.stdout.buffer.write(text.encode() + b"\n" + END + b"\n")
    sys.stdout.buffer.flush()


def messages():
    buffer = b""
    while chunk := os.read(0, 65536):
        buffer += chunk
        while END in buffer:
            message, buffer = buffer.split(END, 1)
            yield message.decode().strip()


def error(text):
    return f"<rpc-error><error-type>protocol</error-type><error-tag>operation-failed</error-tag><error-severity>error</error-severity><error-message>\n{text}\n</error-message></rpc-error>"


def answer(operation):
    name = re.sub("{.*}", "", operation.tag)
    try:
        if (configured := config.answer(operation)) is not None:
            return configured
    except config.Refused as refused:
        return error(str(refused))
    path = f"/fake/replies/{name}.xml"
    if any(child.tag.endswith("extensive") for child in operation):
        path = f"/fake/replies/{name}-extensive.xml"
    if os.path.exists(path):
        with open(path, encoding="utf-8") as file:
            return file.read()
    return error("syntax error, expecting &lt;command&gt;")


send(f'<hello xmlns="{BASE}"><capabilities><capability>{BASE}</capability><capability>urn:ietf:params:xml:ns:netconf:capability:candidate:1.0</capability>'
     '<capability>urn:ietf:params:xml:ns:netconf:capability:confirmed-commit:1.0</capability><capability>http://xml.juniper.net/netconf/junos/1.0</capability></capabilities><session-id>4242</session-id></hello>')
for text in messages():
    root = ET.fromstring(re.sub(r"^<\?xml[^>]*\?>", "", text))
    if root.tag.endswith("hello"):
        continue
    operation = root[0]
    closing = operation.tag.endswith("close-session")
    send(f'<rpc-reply xmlns="{BASE}" xmlns:junos="{JUNOS}" message-id="{root.get("message-id")}">{"<ok/>" if closing else answer(operation)}</rpc-reply>')
    if closing:
        break
