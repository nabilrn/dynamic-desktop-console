"""Loopback-only HTTP and untrusted HTTPS fixtures for the Windows integration suite."""
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import ssl
import subprocess
import tempfile
import threading
from urllib.parse import urlsplit


class Pages(SimpleHTTPRequestHandler):
    attempts = set()
    lock = threading.Lock()

    def do_GET(self):
        if urlsplit(self.path).path == "/retry-once":
            with self.lock:
                first = self.path not in self.attempts
                self.attempts.add(self.path)
            if first:
                self.send_response(503)
                self.send_header("Retry-After", "9")
                self.send_header("Content-Length", "0")
                self.end_headers()
                return
            self.path = "/index.html"
        super().do_GET()


def main():
    serve = partial(Pages, directory=str(Path(__file__).parent))
    with tempfile.TemporaryDirectory() as directory:
        cert = str(Path(directory) / "cert.pem")
        key = str(Path(directory) / "key.pem")
        subprocess.run(["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes",
                        "-subj", "/CN=localhost", "-days", "1", "-keyout", key,
                        "-out", cert], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(cert, key)
        with ThreadingHTTPServer(("127.0.0.1", 8766), serve) as tls:
            tls.socket = context.wrap_socket(tls.socket, server_side=True)
            threading.Thread(target=tls.serve_forever, daemon=True).start()
            with ThreadingHTTPServer(("127.0.0.1", 8765), serve) as http:
                http.serve_forever()


if __name__ == "__main__":
    main()
