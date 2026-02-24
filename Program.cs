class Program
{
    static void Main(string[] args)
    {
        var server = new LanServer(7777);
        server.Start();
    }
}