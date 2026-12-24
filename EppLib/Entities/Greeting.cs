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
using System.Collections.Generic;
using System.Xml;

namespace EppLib.Entities
{
    /// <summary>
    /// The greeting a registry sends on connect and in reply to <see cref="Hello"/> (RFC 5730
    /// section 2.4). Elements the registry leaves out are null or empty lists. The data collection
    /// policy (dcp) is not parsed; read it from <see cref="EppResponse.Xml"/>.
    /// </summary>
    public class Greeting : EppResponse
    {
        public Greeting(string xml) : base(xml) { }

        public Greeting(byte[] bytes) : base(bytes) { }

        /// <summary>The name of the server (svID).</summary>
        public string ServerId { get; private set; }

        /// <summary>The server's current date and time (svDate), as sent.</summary>
        public string ServerDate { get; private set; }

        // The base constructor fills these lists. Field initializers run before it, so they exist by then.
        private readonly List<string> versions = new List<string>();
        private readonly List<string> languages = new List<string>();
        private readonly List<string> objectNamespaces = new List<string>();
        private readonly List<string> extensionNamespaces = new List<string>();

        /// <summary>The protocol versions the server supports (version).</summary>
        public IList<string> Versions { get { return versions; } }

        /// <summary>The languages the server supports for response text (lang).</summary>
        public IList<string> Languages { get { return languages; } }

        /// <summary>The namespaces of the objects the server manages (objURI).</summary>
        public IList<string> ObjectNamespaces { get { return objectNamespaces; } }

        /// <summary>The namespaces of the extensions the server supports (extURI).</summary>
        public IList<string> ExtensionNamespaces { get { return extensionNamespaces; } }

        protected override void ProcessDataNode(XmlDocument doc, XmlNamespaceManager namespaces)
        {
            var greeting = doc.SelectSingleNode("/ns:epp/ns:greeting", namespaces);

            if (greeting == null) return;

            ServerId = greeting.SelectSingleNode("ns:svID", namespaces)?.InnerText.Trim();
            ServerDate = greeting.SelectSingleNode("ns:svDate", namespaces)?.InnerText.Trim();

            AddValues(versions, greeting, "ns:svcMenu/ns:version", namespaces);
            AddValues(languages, greeting, "ns:svcMenu/ns:lang", namespaces);
            AddValues(objectNamespaces, greeting, "ns:svcMenu/ns:objURI", namespaces);
            AddValues(extensionNamespaces, greeting, "ns:svcMenu/ns:svcExtension/ns:extURI", namespaces);
        }

        private static void AddValues(List<string> values, XmlNode greeting, string path, XmlNamespaceManager namespaces)
        {
            foreach (XmlNode node in greeting.SelectNodes(path, namespaces))
            {
                values.Add(node.InnerText.Trim());
            }
        }
    }
}
