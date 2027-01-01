using System.Globalization;
using Daqifi.Core.BoardChecks;

// Checks one board over one link, or stands in for a board. scripts/nightly/README.md says how the nightly run uses it.
//   run <serial port | tcp:address[:port] | sim:127.0.0.1:port> --serial <hex> --out <file> [--rows a,b] [--analog-wire 0:0] [--digital-wire 3:4] [--sd]
//   simulate <tcp port> [--fault lose|slow|deaf|cut-wire]
//   list
// Exit codes: 0 all passed, 1 a check failed, 2 wrong arguments, 3 a check hung and the ones after it did not run,
// 4 it is another board, or it works for somebody else, and the run ended there.
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
try
{
    switch (args)
    {
        case ["list"]:
            foreach (var row in Checks.All)
            {
                Console.WriteLine($"{row.Name}: {row.What}");
            }

            return 0;
        case ["simulate", var port, .. var rest]:
            await SimulatedBoard.ServeAsync(int.Parse(port), rest is ["--fault", var fault] ? fault : null);
            return 0;
        case ["run", var target, .. var rest]:
            return await Checks.RunAsync(RunOptions.Parse(target, rest));
        default:
            Console.Error.WriteLine("run <serial port | tcp:address[:port]> --serial <hex> --out <file>, simulate <tcp port>, or list");
            return 2;
    }
}
catch (ArgumentException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}
