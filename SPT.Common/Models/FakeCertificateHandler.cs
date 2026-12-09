using UnityEngine.Networking;

namespace SPT.Common.Models;

public class FakeCertificateHandler : CertificateHandler
{
    // Public because the publicized Unity references show this protected member as public
    public override bool ValidateCertificate(byte[] certificateData) => true;
}
