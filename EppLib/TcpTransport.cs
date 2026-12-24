// Copyright 2012 Code Maker Inc. (http://codemaker.net)
//  
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//  
//      http://www.apache.org/licenses/LICENSE-2.0
//  
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
using System;
using System.Net.Sockets;

using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
/**/
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Net.Security;
using EppLib.Entities;


/*
using OpenSSL;
using OpenSSL.Core;
using OpenSSL.X509;*/


namespace EppLib
{
    /// <summary>
    /// Encapsulates the TCP transport
    /// </summary>
    public class TcpTransport : ITransport
    {
        /// <summary>
        /// The default for <see cref="MaxFrameSize"/>: 16 MiB.
        /// </summary>
        public const int DefaultMaxFrameSize = 16 * 1024 * 1024;

        // RFC 5734 section 4: the 4-byte length header counts itself.
        private const int HeaderSize = 4;

        private TcpClient client;
        private SslStream stream;

        private readonly string EPP_REGISTRY_COM;
        private readonly int PORT;

        private readonly int READ_TIMEOUT;
        private readonly int WRITE_TIMEOUT;

        private readonly bool loggingEnabled;
        private readonly X509Certificate clientCertificate;

        public TcpTransport(string host, int port, X509Certificate clientCertificate, bool loggingEnabled = false, int readTimeout = Timeout.Infinite, int writeTimeout = Timeout.Infinite)
        {
            EPP_REGISTRY_COM = host;
            PORT = port;
            READ_TIMEOUT = readTimeout;
            WRITE_TIMEOUT = writeTimeout;
            this.loggingEnabled = loggingEnabled;
            this.clientCertificate = clientCertificate;
        }

        /// <summary>
        /// Overrides how the registry's server certificate is validated. By default the certificate must
        /// chain to a trusted root and match the host name. Set this only for test environments that use
        /// self-signed certificates, and prefer pinning the expected certificate over accepting any.
        /// </summary>
        public RemoteCertificateValidationCallback ServerCertificateValidationCallback { get; set; }

        /// <summary>
        /// The largest response payload, in bytes, that <see cref="Read"/> accepts. A frame whose length
        /// header announces more is refused with an <see cref="EppException"/> before any of it is
        /// allocated. Defaults to <see cref="DefaultMaxFrameSize"/>.
        /// </summary>
        public int MaxFrameSize { get; set; } = DefaultMaxFrameSize;

        /// <summary>
        /// How long <see cref="Connect"/> waits for the TCP connection, in milliseconds. Defaults to
        /// <see cref="Timeout.Infinite"/>, which leaves it to the operating system. The TLS handshake
        /// is bounded by the read and write timeouts given to the constructor.
        /// </summary>
        public int ConnectTimeout { get; set; } = Timeout.Infinite;

        /// <summary>
        /// Connect to the registry end point
        /// </summary>
        public void Connect(SslProtocols sslProtocols)
        {
            Disconnect();

            var tcpClient = new TcpClient();
            SslStream sslStream = null;

            try
            {
                ConnectTcp(tcpClient);

                sslStream = new SslStream(tcpClient.GetStream(), false, ServerCertificateValidationCallback ?? ValidateServerCertificate)
                            {
                                ReadTimeout = READ_TIMEOUT,
                                WriteTimeout = WRITE_TIMEOUT
                            };

                var clientCertificates = clientCertificate != null
                    ? new X509CertificateCollection { clientCertificate }
                    : null;

                // The protocol list applies with and without a client certificate.
                sslStream.AuthenticateAsClient(EPP_REGISTRY_COM, clientCertificates, sslProtocols, false);
            }
            catch
            {
                // A failed connect or handshake must not leave a socket or a half-open stream behind.
                sslStream?.Dispose();
                tcpClient.Dispose();
                throw;
            }

            client = tcpClient;
            stream = sslStream;
        }

        private void ConnectTcp(TcpClient tcpClient)
        {
            if (ConnectTimeout == Timeout.Infinite)
            {
                tcpClient.Connect(EPP_REGISTRY_COM, PORT);
                return;
            }

            var connecting = tcpClient.ConnectAsync(EPP_REGISTRY_COM, PORT);

            // Waiting on the handle does not throw; Task.Wait would wrap a failure in AggregateException.
            if (!((IAsyncResult)connecting).AsyncWaitHandle.WaitOne(ConnectTimeout))
            {
                // The attempt may still fail after the client is disposed; observe that failure.
                connecting.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new EppException("Timed out after " + ConnectTimeout + " ms connecting to " + EPP_REGISTRY_COM + ":" + PORT + ".");
            }

            // Rethrows the original SocketException rather than an AggregateException.
            connecting.GetAwaiter().GetResult();
        }

        
        private static bool ValidateServerCertificate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors sslPolicyErrors)
        {
            return sslPolicyErrors == SslPolicyErrors.None;
        }

        /// <summary>
        /// Disconnect from the registry end point. Does nothing when not connected.
        /// </summary>
        public void Disconnect()
        {
            if (stream != null)
            {
                stream.Close();
                stream = null;
            }

            if (client != null)
            {
                client.Dispose();
                client = null;
            }
        }

        /// <summary>
        /// Read the command response
        /// </summary>
        /// <returns></returns>
        public byte[] Read()
        {
            var connected = ConnectedStream();

            var lenghtBytes = new byte[HeaderSize];

            ReadExactly(connected, lenghtBytes, "Unexpectedly reached end of the EPP response stream.");

            // Big-endian on every platform; BitConverter would follow the CPU's byte order.
            var frameLength = ((long)lenghtBytes[0] << 24) | ((long)lenghtBytes[1] << 16) | ((long)lenghtBytes[2] << 8) | lenghtBytes[3];

            if (frameLength < HeaderSize)
            {
                throw new EppException("Invalid EPP frame: the length header is " + frameLength + ", smaller than the " + HeaderSize + "-byte header itself.");
            }

            var length = frameLength - HeaderSize;

            if (length > MaxFrameSize)
            {
                throw new EppException("Invalid EPP frame: " + length + " bytes exceeds the MaxFrameSize of " + MaxFrameSize + " bytes.");
            }

            if (loggingEnabled)
            {
                Debug.Log("Reading " + length + " bytes.");
            }

            var bytes = new byte[length];

            ReadExactly(connected, bytes, "Unexpectedly reached end of the EPP response stream.");

            if (loggingEnabled)
            {
                Debug.Log("****************** Received ******************");
                Debug.Log(bytes);
            }

            return bytes;
        }

        private static void ReadExactly(SslStream source, byte[] buffer, string endOfStreamMessage)
        {
            var read = 0;

            while (read < buffer.Length)
            {
                var readNow = source.Read(buffer, read, buffer.Length - read);

                if (readNow == 0)
                {
                    throw new EppException(endOfStreamMessage);
                }

                read += readNow;
            }
        }

        /// <summary>
        /// Writes an XmlDocument to the transport stream
        /// </summary>
        /// <param name="s"></param>
        public void Write(XmlDocument s)
        {
            var connected = ConnectedStream();

            var bytes = GetBytes(s);

            var lenght = bytes.Length + HeaderSize;

            var lenghtBytes = new[]
            {
                (byte)(lenght >> 24),
                (byte)(lenght >> 16),
                (byte)(lenght >> 8),
                (byte)lenght
            };

            connected.Write(lenghtBytes, 0, HeaderSize);

            connected.Write(bytes, 0, bytes.Length);
            connected.Flush();

            if (loggingEnabled)
            {
                Debug.Log("****************** Sending ******************");
                Debug.Log(bytes);
            }

        }

        private SslStream ConnectedStream()
        {
            if (stream == null)
            {
                throw new EppException("The transport is not connected. Call Connect() first.");
            }

            return stream;
        }

        private static byte[] GetBytes(XmlDocument s)
        {
            return Encoding.UTF8.GetBytes(s.OuterXml);
        }

        public void Dispose()
        {
            if (stream!=null)
            {
                stream.Dispose();
                stream = null;
            }

            if (client != null)
            {
                client.Dispose();
                client = null;
            }
        }
    }
}
