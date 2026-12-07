using System.ComponentModel;
using System.IO;
using Npgsql;
using SmartCore.Identity.Bff;

internal sealed class BffRefreshCheckFailureException : Exception
{
    private BffRefreshCheckFailureException(string checkName,string safeCause)
        :base("BFF refresh check failed")
    {
        CheckName=checkName;
        SafeCause=safeCause;
    }

    public string CheckName { get; }
    public string SafeCause { get; }

    public static BffRefreshCheckFailureException AssertionFailed(string checkName)
        =>new(checkName,"assertion_evaluated_false");

    public static BffRefreshCheckFailureException FromException(string checkName,Exception error)
        =>new(checkName,Classify(error));

    private static string Classify(Exception error)=>error switch
    {
        Win32Exception e=>"child_process_launch_failed_native_code_"+e.NativeErrorCode,
        FileNotFoundException=>"required_test_file_missing",
        DirectoryNotFoundException=>"test_working_directory_missing",
        TimeoutException=>"bounded_wait_expired",
        PostgresException e=>"postgresql_error_"+e.SqlState,
        NpgsqlException=>"postgresql_transport_failure",
        BffError e=>"bff_error_"+e.Code,
        IOException=>"test_process_io_failure",
        InvalidOperationException=>"invalid_test_state",
        _=>"unexpected_"+error.GetType().Name
    };
}
