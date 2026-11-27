Imports System
Imports System.Data
Imports System.Collections
Module Harness
    Sub Main(args As String())
        Dim dt As New DataTable()
        Dim a As New SortedList()
        ' Optional live mode: HARNESS_LIVE_URL / HARNESS_LIVE_TOKEN override the mock (token never printed)
        Dim liveUrl As String = Environment.GetEnvironmentVariable("HARNESS_LIVE_URL")
        Dim liveToken As String = Environment.GetEnvironmentVariable("HARNESS_LIVE_TOKEN")
        a("DynatracePlatformUrl") = If(String.IsNullOrEmpty(liveUrl), "http://127.0.0.1:8765/", liveUrl)
        a("DynatracePlatformToken") = If(String.IsNullOrEmpty(liveToken), "dt0s16.TEST", liveToken)
        If args.Length > 2 AndAlso args(2) <> "" Then a("ResolvedWithin") = args(2)
        a("Mode") = If(args.Length > 0, args(0), "ALL")
        a("ExcludeMaintenance") = "True"
        a("OpenCreatedWithin") = If(args.Length > 1, args(1), "")
        Call New TransformationScript().Transform(dt, a)
        Console.WriteLine("ROWS: " & dt.Rows.Count)
        For Each r As DataRow In dt.Rows
            Console.WriteLine("----")
            For Each c As DataColumn In dt.Columns
                Dim v As String = Convert.ToString(r(c))
                If v <> "" Then Console.WriteLine(c.ColumnName & " = " & v.Replace(Environment.NewLine, " | "))
            Next
        Next
    End Sub
End Module
