using System.Runtime.CompilerServices;

// The tests reach the internal helpers rather than a public test seam: the
// parsers and accumulators they cover are implementation detail that happens
// to be exactly where the bugs live, and widening them to public so they could
// be tested would be letting the test suite design the API.
[assembly: InternalsVisibleTo("ForgePilot.Tests")]
