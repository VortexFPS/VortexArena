#!/usr/bin/env python3
"""Make the release signing key from the password that stands for it.

The password manager holds one long random password, and the minisign key pair is worked out from it. The same
password always gives the same pair. So the private key never has to exist as a file, on a clipboard or on a screen.
See docs/RELEASING.md, "Signing the update feed".

The password is read from standard input:

  ... | python tools/release-signing-key.py --public > tools/release-signing.pub
  ... | python tools/release-signing-key.py --secret | gh secret set MINISIGN_SECRET_KEY --repo VortexFPS/VortexArena

Needs the `cryptography` package. Changing LABEL, or how the bytes below are made, changes the key.
"""

import argparse
import base64
import hashlib
import sys

from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

LABEL = b"Vortex Arena release signing key, version 1\n"


def key_pair(password):
    """(public key file, private key file) in minisign's format, with no password on the private one."""
    # A plain hash is enough only because the password is random. One that a person chose could be guessed.
    if len(password) < 40 or len(set(password)) < 16:
        raise ValueError("that is not the generated password: it must have at least 40 random characters")
    seed = hashlib.sha256(LABEL + password.encode("utf-8")).digest()
    public = Ed25519PrivateKey.from_private_bytes(seed).public_key().public_bytes(Encoding.Raw, PublicFormat.Raw)
    key_id = hashlib.sha256(LABEL + public).digest()[:8]
    shown_id = f"{int.from_bytes(key_id, 'little'):016X}"

    secret = seed + public
    checksum = hashlib.blake2b(b"Ed" + key_id + secret, digest_size=32).digest()
    # Signature algorithm, no key derivation, checksum algorithm, then an unused salt and two unused limits.
    private = b"Ed" + b"\0\0" + b"B2" + bytes(32 + 8 + 8) + key_id + secret + checksum
    return (f"untrusted comment: minisign public key {shown_id}\n{base64.b64encode(b'Ed' + key_id + public).decode()}\n",
            f"untrusted comment: minisign secret key {shown_id}\n{base64.b64encode(private).decode()}\n")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    which = ap.add_mutually_exclusive_group(required=True)
    which.add_argument("--public", action="store_true", help="print the public key file")
    which.add_argument("--secret", action="store_true", help="print the private key file, to another program only")
    args = ap.parse_args()
    if args.secret and sys.stdout.isatty():
        ap.error("--secret does not print to a screen; pipe it to the program that needs it")
    try:
        public, private = key_pair(sys.stdin.read().strip())
    except ValueError as e:
        print(f"ERROR: {e}", file=sys.stderr)
        return 1
    sys.stdout.reconfigure(newline="\n")
    sys.stdout.write(public if args.public else private)
    return 0


if __name__ == "__main__":
    sys.exit(main())
