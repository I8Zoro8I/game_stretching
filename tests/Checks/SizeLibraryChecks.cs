using System.IO;
using WindowProbe;

static class SizeLibraryChecks
{
    public static void Run()
    {
        var dir = Directory.CreateTempSubdirectory("sizes-");
        string file = Path.Combine(dir.FullName, "sizes.json");
        void Require(bool ok) { if (!ok) throw new InvalidOperationException("size library"); }
        void Reject(Action change)
        {
            try { change(); }
            catch (InvalidOperationException) { return; }
            Require(false);
        }
        try
        {
            var saved = new SizeLibrary(file);
            Pixels first = new(1024, 768), second = new(1600, 900);
            saved.Add(first);
            saved.Add(second);
            Reject(() => saved.Add(first));
            Reject(() => saved.Add(default));
            Reject(() => saved.Add(Pixels.Presets[0]));
            Reject(() => saved.Remove(Thumbnail.Output));
            Require(new SizeLibrary(file).Items.SequenceEqual([first, second]));
            saved.Remove(first);
            Require(new SizeLibrary(file).Items.Single() == second);
            File.WriteAllText(file, "incomplete");
            saved = new SizeLibrary(file);
            Require(saved.Items.Count == 0 && saved.Warning != null);
            saved.Add(first);
            Require(File.ReadAllText(dir.GetFiles("*.bak").Single().FullName) == "incomplete");
            Require(new SizeLibrary(file).Items.Single() == first);
            var bad = new SizeLibrary(Path.Combine(file, "bad"));
            Reject(() => bad.Add(first));
            Require(bad.Items.Count == 0);
            Console.WriteLine("PASS size persistence, validation, recovery and I/O failure");
        }
        finally
        {
            foreach (var item in dir.GetFiles()) item.Delete();
            dir.Delete();
        }
    }
}
