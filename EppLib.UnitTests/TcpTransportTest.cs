using EppLib.Entities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace EppLib.Tests
{
    /// <summary>
    /// Tests TcpTransport against a loopback TLS server that writes scripted bytes.
    /// </summary>
    [TestClass]
    public class TcpTransportTest
    {
        private static X509Certificate2 serverCertificate;

        /// <summary>Creates the self-signed certificate the loopback server uses.</summary>
        [ClassInitialize]
        public static void CreateCertificate(TestContext context)
        {
            using (var key = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName("localhost");
                request.CertificateExtensions.Add(san.Build());

                using (var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1)))
                {
                    // SslStream needs a certificate whose private key can be used by the server.
                    serverCertificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
                }
            }
        }

        /// <summary>Disposes the server certificate.</summary>
        [ClassCleanup]
        public static void DisposeCertificate()
        {
            serverCertificate?.Dispose();
        }

        /// <summary>
        /// A one-connection TLS server on 127.0.0.1. The script runs after the handshake.
        /// </summary>
        private sealed class LoopbackServer : IDisposable
        {
            private readonly TcpListener listener;
            private readonly Task serverTask;

            public int Port { get; }
            public SslProtocols NegotiatedProtocol { get; private set; }

            public LoopbackServer(Action<SslStream> script, SslProtocols protocols = SslProtocols.None, bool handshake = true)
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;

                serverTask = Task.Run(() =>
                {
                    using (var tcp = listener.AcceptTcpClient())
                    using (var ssl = new SslStream(tcp.GetStream(), false))
                    {
                        if (!handshake)
                        {
                            // Accepts TCP and then says nothing, like a stalled registry.
                            Thread.Sleep(3000);
                            return;
                        }

                        ssl.AuthenticateAsServer(serverCertificate, false, protocols, false);
                        NegotiatedProtocol = ssl.SslProtocol;
                        script(ssl);
                    }
                });
            }

            public void Dispose()
            {
                listener.Stop();
                try
                {
                    serverTask.Wait(5000);
                }
                catch (AggregateException)
                {
                    // The client may close first; the server's own errors are not under test.
                }
            }
        }

        private static TcpTransport Client(int port, int readTimeout = 5000)
        {
            var thumbprint = serverCertificate.Thumbprint;
            return new TcpTransport("localhost", port, null, false, readTimeout, 5000)
            {
                // Pin the loopback server's certificate.
                ServerCertificateValidationCallback = (sender, certificate, chain, errors) =>
                    certificate != null && new X509Certificate2(certificate).Thumbprint == thumbprint
            };
        }

        private static byte[] Header(uint length)
        {
            return new[] { (byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length };
        }

        private static byte[] Frame(string xml)
        {
            var payload = System.Text.Encoding.UTF8.GetBytes(xml);
            var frame = new byte[payload.Length + 4];
            Array.Copy(Header((uint)frame.Length), frame, 4);
            Array.Copy(payload, 0, frame, 4, payload.Length);
            return frame;
        }

        private static void Send(SslStream ssl, byte[] bytes)
        {
            ssl.Write(bytes, 0, bytes.Length);
            ssl.Flush();
        }

        private const string Greeting = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><epp xmlns=\"urn:ietf:params:xml:ns:epp-1.0\"><greeting><svID>loopback</svID></greeting></epp>";

        /// <summary>A well-formed frame is returned without its header.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void ReadsAFrame()
        {
            using (var server = new LoopbackServer(ssl => Send(ssl, Frame(Greeting))))
            using (var transport = Client(server.Port))
            {
                transport.Connect(SslProtocols.None);

                Assert.AreEqual(Greeting, System.Text.Encoding.UTF8.GetString(transport.Read()));
            }
        }

        /// <summary>A header and body that arrive one byte per TLS record are reassembled.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void ReadsAFrameDeliveredOneByteAtATime()
        {
            using (var server = new LoopbackServer(ssl =>
            {
                foreach (var b in Frame(Greeting))
                {
                    Send(ssl, new[] { b });
                }
            }))
            using (var transport = Client(server.Port))
            {
                transport.Connect(SslProtocols.None);

                Assert.AreEqual(Greeting, System.Text.Encoding.UTF8.GetString(transport.Read()));
            }
        }

        /// <summary>Lengths below the 4-byte header are refused as EppException, not OverflowException.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void RejectsALengthSmallerThanTheHeader()
        {
            foreach (var length in new uint[] { 0, 1, 2, 3 })
            {
                using (var server = new LoopbackServer(ssl => Send(ssl, Header(length))))
                using (var transport = Client(server.Port))
                {
                    transport.Connect(SslProtocols.None);

                    var error = Assert.ThrowsException<EppException>(() => transport.Read());
                    StringAssert.Contains(error.Message, "smaller than the 4-byte header");
                }
            }
        }

        /// <summary>
        /// Lengths with the top bit set used to become negative and throw OverflowException; large ones
        /// were allocated as sent. Both are refused before any allocation.
        /// </summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void RejectsAHugeLength()
        {
            foreach (var length in new uint[] { 0x80000000, 0xFFFFFFFF, 0x7FFFFFFF })
            {
                using (var server = new LoopbackServer(ssl => Send(ssl, Header(length))))
                using (var transport = Client(server.Port))
                {
                    transport.Connect(SslProtocols.None);

                    var error = Assert.ThrowsException<EppException>(() => transport.Read());
                    StringAssert.Contains(error.Message, "exceeds the MaxFrameSize of 16777216 bytes");
                }
            }
        }

        /// <summary>MaxFrameSize can be lowered, and a frame of exactly that size is accepted.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void HonoursMaxFrameSize()
        {
            var size = System.Text.Encoding.UTF8.GetByteCount(Greeting);

            using (var server = new LoopbackServer(ssl => Send(ssl, Frame(Greeting))))
            using (var transport = Client(server.Port))
            {
                transport.MaxFrameSize = size;
                transport.Connect(SslProtocols.None);
                Assert.AreEqual(size, transport.Read().Length);
            }

            using (var server = new LoopbackServer(ssl => Send(ssl, Frame(Greeting))))
            using (var transport = Client(server.Port))
            {
                transport.MaxFrameSize = size - 1;
                transport.Connect(SslProtocols.None);
                var error = Assert.ThrowsException<EppException>(() => transport.Read());
                StringAssert.Contains(error.Message, size + " bytes exceeds the MaxFrameSize of " + (size - 1) + " bytes");
            }
        }

        /// <summary>A connection closed in the middle of the body is an EppException.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void RejectsATruncatedBody()
        {
            using (var server = new LoopbackServer(ssl =>
            {
                var frame = Frame(Greeting);
                ssl.Write(frame, 0, frame.Length / 2);
                ssl.Flush();
            }))
            using (var transport = Client(server.Port))
            {
                transport.Connect(SslProtocols.None);

                var error = Assert.ThrowsException<EppException>(() => transport.Read());
                StringAssert.Contains(error.Message, "end of the EPP response stream");
            }
        }

        /// <summary>The header is written big-endian, with a length that counts the header.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void WritesABigEndianHeader()
        {
            var received = new byte[4];
            using (var server = new LoopbackServer(ssl =>
            {
                var read = 0;
                while (read < 4)
                {
                    read += ssl.Read(received, read, 4 - read);
                }
            }))
            using (var transport = Client(server.Port))
            {
                transport.Connect(SslProtocols.None);
                var document = new XmlDocument();
                document.LoadXml("<hello/>");

                transport.Write(document);
                transport.Disconnect();
            }

            var expected = 4 + System.Text.Encoding.UTF8.GetByteCount(new XmlDocument { InnerXml = "<hello/>" }.OuterXml);
            CollectionAssert.AreEqual(Header((uint)expected), received);
        }

        /// <summary>
        /// Without a client certificate, the sslProtocols argument used to be ignored.
        /// </summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void HonoursSslProtocolsWithoutAClientCertificate()
        {
            using (var server = new LoopbackServer(ssl => Send(ssl, Frame(Greeting)), SslProtocols.Tls12 | SslProtocols.Tls13))
            using (var transport = Client(server.Port))
            {
                transport.Connect(SslProtocols.Tls12);
                transport.Read();

                Assert.AreEqual(SslProtocols.Tls12, server.NegotiatedProtocol);
            }
        }

        /// <summary>Read, Write and Disconnect before Connect: an EppException, not NullReferenceException.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void FailsClearlyWhenNotConnected()
        {
            using (var transport = new TcpTransport("localhost", 700, null))
            {
                StringAssert.Contains(Assert.ThrowsException<EppException>(() => transport.Read()).Message, "not connected");
                StringAssert.Contains(Assert.ThrowsException<EppException>(() => transport.Write(new XmlDocument())).Message, "not connected");

                transport.Disconnect();
            }
        }

        /// <summary>
        /// A registry that accepts TCP but never completes the handshake fails Connect after the read
        /// timeout, and leaves the transport unconnected rather than holding a half-open stream.
        /// </summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void AFailedHandshakeLeavesTheTransportUnconnected()
        {
            using (var server = new LoopbackServer(ssl => { }, handshake: false))
            using (var transport = Client(server.Port, readTimeout: 300))
            {
                Assert.ThrowsException<IOException>(() => transport.Connect(SslProtocols.None));

                StringAssert.Contains(Assert.ThrowsException<EppException>(() => transport.Read()).Message, "not connected");
            }
        }

        /// <summary>With ConnectTimeout set, a refused connection still surfaces as a SocketException.</summary>
        [TestMethod]
        [TestCategory("Transport")]
        public void ConnectTimeoutKeepsTheSocketException()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            using (var transport = new TcpTransport("127.0.0.1", port, null) { ConnectTimeout = 2000 })
            {
                Assert.ThrowsException<SocketException>(() => transport.Connect(SslProtocols.None));
            }
        }
    }
}
