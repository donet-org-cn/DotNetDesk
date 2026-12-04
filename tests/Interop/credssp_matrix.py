"""Optional loopback interoperability test. Uses pyspnego 0.13.0 and the production .NET RDP client."""
import hashlib
import os
from pathlib import Path
import socket
import ssl
import struct
import subprocess
import tempfile
from concurrent.futures import ThreadPoolExecutor

import spnego
from spnego import _credssp, tls
from spnego.channel_bindings import GssChannelBindings

HERE = Path(__file__).resolve().parent
PASSWORD = "  Mock#09&中!  "


def accept_connection(listener, server, scenario, version):
    with listener.accept()[0] as peer, peer.makefile("rb", buffering=0) as wire:
        peer.settimeout(10)
        request = bytearray()
        while len(request) < 19:
            chunk = wire.read(19 - len(request))
            if not chunk:
                raise EOFError("Missing RDP negotiation")
            request.extend(chunk)
        peer.sendall(bytes.fromhex("030000130ED000000000000200080008000000"))
        try:
            while not server.complete:
                packet = peer.recv(65536)
                if not packet:
                    break
                output = server.step(packet)
                if output:
                    peer.sendall(output)
        except (ConnectionAbortedError, ConnectionResetError):
            if scenario == "accept":
                raise
        if scenario != "accept":
            assert not server.complete, "Credentials were unexpectedly delegated"
            return
        credential = server.get_extra_info("client_credential")
        assert server.complete and server.get_extra_info("protocol_version") == version
        assert (credential.domain_name, credential.username, credential.password) == ("FIXTURE", "client", PASSWORD)
        peer.sendall(server.wrap(struct.pack("<I", 5)).data)


def run_case(client, certfile, public_key, digest, version, tls_version, scenario):
    context = tls.default_tls_context("accept")
    context.public_key = public_key
    context.context.minimum_version = context.context.maximum_version = tls_version
    context.context.load_cert_chain(certfile)
    bindings = GssChannelBindings(application_data=b"tls-server-end-point:" + digest)
    negotiate = spnego.server(protocol="negotiate", options=spnego.NegotiateOptions.use_negotiate, channel_bindings=bindings)
    server = spnego.server(protocol="credssp", credssp_min_protocol=2, credssp_tls_context=context, credssp_negotiate_context=negotiate)
    # Override only the independent fixture's advertised capability and its outgoing proof in the negative case.
    original_version, original_proof = _credssp._CREDSSP_VERSION, _credssp._get_pub_key_auth

    def proof(key, direction, nonce):
        result = original_proof(key, direction, nonce)
        if scenario == "bad-proof" and direction == "accept":
            return bytes([result[0] ^ 1]) + result[1:]
        return result

    try:
        _credssp._CREDSSP_VERSION, _credssp._get_pub_key_auth = version, proof
        with socket.socket() as listener, ThreadPoolExecutor(max_workers=1) as executor:
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            listener.settimeout(12)
            peer = executor.submit(accept_connection, listener, server, scenario, version)
            port = str(listener.getsockname()[1])
            subprocess.run(["dotnet", str(client), port, digest.hex(), scenario], timeout=18, check=True)
            peer.result(timeout=12)
        print(f"{tls_version.name} / CredSSP {version} / {scenario} passed", flush=True)
    finally:
        _credssp._CREDSSP_VERSION, _credssp._get_pub_key_auth = original_version, original_proof


if __name__ == "__main__":
    subprocess.run(["dotnet", "build", str(HERE / "LoopbackClient.csproj"), "-c", "Release"], check=True)
    client = HERE / "bin/Release/net10.0/LoopbackClient.dll"
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory)
        userfile = path / "users.txt"
        userfile.write_text(f"FIXTURE:client:{PASSWORD}\n", encoding="utf-8")
        os.environ["NTLM_USER_FILE"] = str(userfile)
        pem, private_key, public_key = tls.generate_tls_certificate()
        certfile = path / "server.pem"
        certfile.write_bytes(pem + private_key)
        digest = hashlib.sha256(ssl.PEM_cert_to_DER_cert(pem.decode())).digest()
        for wire in [ssl.TLSVersion.TLSv1_2, ssl.TLSVersion.TLSv1_3]:
            for version in range(2, 7):
                run_case(client, certfile, public_key, digest, version, wire, "accept")
        for version in [2, 4, 5, 6]:
            run_case(client, certfile, public_key, digest, version, ssl.TLSVersion.TLSv1_2, "bad-proof")
        run_case(client, certfile, public_key, digest, 4, ssl.TLSVersion.TLSv1_2, "decline")
