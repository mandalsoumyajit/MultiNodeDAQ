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

    def test_replicated_x(self):
        header = ax.HEADER.pack(b'AX3R', ax.RATE, ax.SAMPLES, 1)
        blocks = b''.join(i.to_bytes(4, 'big') + self.block[4:] for i in range(3))
        with tempfile.TemporaryDirectory() as folder, socket.socket() as listener:
            listener.bind(('127.0.0.1', 0))
            listener.listen()
            listener.settimeout(3)
            path = Path(folder)/'x.a3r'
            token = b'1'*32
            def serve():
                conn,_ = listener.accept()
                with conn, conn.makefile('rb') as f:
                    self.assertEqual(ax.exact(f,44),ax.REQUEST.pack(b'AX3R',1,3,token))
                    conn.sendall(header+blocks+ax.STATS.pack(b'A3ST',1,2,1,2,90000)
                                 +ax.HEADER.pack(b'DONE',0,3,3))
            with ThreadPoolExecutor(1) as pool:
                task = pool.submit(serve)
                arrivals = []
                result = ax.acquire(*listener.getsockname(),token,1,3,path,3,
                                    replicate=True,arrivals=arrivals)
                task.result()
            self.assertIn('sd_replay=1',result)
            self.assertEqual(len(arrivals),3)
            self.assertEqual(path.read_bytes(),header+blocks)
            self.assertEqual(ax.verify(path)[0],1)
            with self.assertRaises(ValueError):
                next(ax.samples(path))
            # A different sample with its own valid CRC must still fail.
            other = bytes(6144)
            path.write_bytes(header+blocks[:-6148]+other+zlib.crc32(other).to_bytes(4,'big'))
            with self.assertRaisesRegex(ValueError,'replica differs'):
                ax.verify(path)
