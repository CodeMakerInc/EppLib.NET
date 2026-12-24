using EppLib.Entities;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Authentication;
using System.Text;
using System.Xml;

namespace EppLib.Tests
{
    /// <summary>
    /// Tests Service with a transport that returns scripted responses.
    /// </summary>
    [TestClass]
    public class ServiceTest
    {
        private sealed class FakeTransport : ITransport
        {
            private readonly Queue<string> responses;

            public FakeTransport(params string[] responses)
            {
                this.responses = new Queue<string>(responses);
            }

            public byte[] Read()
            {
                if (responses.Count == 0)
                {
                    throw new IOException("No more responses.");
                }

                return Encoding.UTF8.GetBytes(responses.Dequeue());
            }

            public void Connect(SslProtocols sslProtocols = SslProtocols.None) { }
            public void Disconnect() { }
            public void Write(XmlDocument xmlDocument) { }
            public void Dispose() { }
        }

        private static string GreetingFrom(string serverId)
        {
            return "<epp xmlns=\"urn:ietf:params:xml:ns:epp-1.0\"><greeting><svID>" + serverId + "</svID></greeting></epp>";
        }

        /// <summary>Connect keeps the greeting, and each Connect replaces it.</summary>
        [TestMethod]
        [TestCategory("Service")]
        public void GreetingIsTheOneFromTheLastConnect()
        {
            var service = new Service(new FakeTransport(GreetingFrom("first"), GreetingFrom("second")));
            Assert.IsNull(service.Greeting);

            service.Connect();
            Assert.AreEqual("first", service.Greeting.ServerId);

            service.Connect();
            Assert.AreEqual("second", service.Greeting.ServerId);

            // The third read fails, so there is no greeting to report.
            Assert.ThrowsException<IOException>(() => service.Connect());
            Assert.IsNull(service.Greeting);
        }

        /// <summary>The full RFC 5730 greeting is available after Connect.</summary>
        [TestMethod]
        [TestCategory("Service")]
        [DeploymentItem("TestData/Greeting1.xml")]
        public void GreetingListsTheServicesOfTheRegistry()
        {
            var service = new Service(new FakeTransport(File.ReadAllText("Greeting1.xml")));
            service.Connect();

            CollectionAssert.AreEqual(new[] { "en", "fr" }, service.Greeting.Languages.ToArray());
            Assert.AreEqual(3, service.Greeting.ObjectNamespaces.Count);
            Assert.AreEqual("http://custom/obj1ext-1.0", service.Greeting.ExtensionNamespaces.Single());
        }

        /// <summary>Elements the registry leaves out are null or empty, not errors.</summary>
        [TestMethod]
        [TestCategory("Service")]
        public void AGreetingWithMissingElementsIsAccepted()
        {
            foreach (var body in new[] { "<greeting/>", "" })
            {
                var greeting = new Greeting("<epp xmlns=\"urn:ietf:params:xml:ns:epp-1.0\">" + body + "</epp>");

                Assert.IsNull(greeting.ServerId);
                Assert.IsNull(greeting.ServerDate);
                Assert.AreEqual(0, greeting.Versions.Count);
                Assert.AreEqual(0, greeting.Languages.Count);
                Assert.AreEqual(0, greeting.ObjectNamespaces.Count);
                Assert.AreEqual(0, greeting.ExtensionNamespaces.Count);
            }
        }

        /// <summary>Connect never parsed the greeting, so a malformed one still must not stop it.</summary>
        [TestMethod]
        [TestCategory("Service")]
        public void AMalformedGreetingDoesNotFailConnect()
        {
            var service = new Service(new FakeTransport("not xml"));

            service.Connect();

            Assert.ThrowsException<XmlException>(() => service.Greeting);
        }
    }
}
