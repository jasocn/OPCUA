namespace IntelliData.Solutions.OPCUA
{

    public class OpcDataException : Exception
    {
        public OpcDataException(string message) : base(message)
        {
        }

        public OpcDataException(string message, Exception inner) : base(message, inner)
        {
        }
    }
}
