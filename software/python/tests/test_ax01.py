import io
import socket
import tempfile
import unittest
import zlib
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

from multinodedaq import ax01 as ax


class TestAX01(unittest.TestCase):
    payload = b"\x80\0\0\x7f\xff\xff" * 1024
    block = bytes(4) + payload + zlib.crc32(payload).to_bytes(4, 'big')
    header = ax.HEADER.pack(b'AX01', ax.RATE, ax.SAMPLES, 1)

    def test_failures(self):
        for bad in (self.block[:-1], b'x'+self.block[1:], self.block[:-1]+bytes([self.block[-1]^1])):
            with self.assertRaises((EOFError, ValueError)):
                list(ax.frames(io.BytesIO(bad),1))

    def run_pair(self, mode, failure=0):
        with tempfile.TemporaryDirectory() as folder, socket.socket() as listener:
            listener.bind(('127.0.0.1',0))
            listener.listen()
            listener.settimeout(3)
            path = Path(folder)/'x.ax1'
            token = b'0'*32
            def serve():
                conn,_=listener.accept()
                with conn, conn.makefile('rb') as f:
                    self.assertEqual(ax.exact(f,44),ax.REQUEST.pack(b'AX01',1,mode,token))
                    conn.sendall(self.header[:3])
                    conn.sendall(self.header[3:])
                    sinks = 3 if mode == 4 else mode
                    if sinks & 2:
                        conn.sendall(self.block)
                    conn.sendall(ax.HEADER.pack(b'DONE',failure,sinks&1,sinks>>1))
            with ThreadPoolExecutor(1) as pool:
                task=pool.submit(serve)
                def record():
                    return ax.acquire(*listener.getsockname(),token,1,mode,path,3)
                if failure:
                    self.assertRaises(ValueError,record)
                    self.assertTrue(path.with_suffix('.part').exists())
                else:
                    record()
                task.result()
            if mode!=1 and not failure:
                self.assertEqual(path.read_bytes(),self.header+self.block)
                self.assertEqual(list(ax.samples(path))[:2],[-8388608,8388607])
            else:
                self.assertFalse(path.exists())

    def test_modes(self):
        for mode in (1,2,3,4):
            self.run_pair(mode)

    def test_failed_close(self):
        self.run_pair(3,12)
