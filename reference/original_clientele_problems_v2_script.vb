Option Explicit On
Option Strict On
Option Compare Binary

Imports System
Imports System.Text
Imports System.Data
Imports System.Collections
Imports System.Collections.Generic
Imports System.Net
Imports System.Net.Http
Imports Newtonsoft.Json
Imports Newtonsoft.Json.Linq

' ADDITIONAL REFERENCES REQUIRED: System.Net.Http.dll, Newtonsoft.Json.dll, System.Core.dll
'
' Clientele ITSM transformation script for Dynatrace Problems API v2 - TEST TOKEN VERSION.
' The transformation retrieves only open P1/P2 problems created in the last 15 minutes.
' Clientele should use ExternalID (Dynatrace problemId) as the unique matching key.

Public Class TransformationScript

	Public Sub Transform(ByVal dt As System.Data.DataTable, ByVal additionalArguments As SortedList)

		System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12

		' These defaults can be overridden by transformation additional arguments with the same names.
		Dim dynatraceBaseUrl As String = Me.GetArgument(additionalArguments, "DynatraceBaseUrl", "https://cgw07476.live.dynatrace.com")
		Dim apiToken As String = "<REDACTED-REVOKED-TOKEN>"
		Dim openFrom As String = Me.GetArgument(additionalArguments, "OpenFrom", "now-15m")
		Dim addJson As Boolean = Me.GetBooleanArgument(additionalArguments, "AddJson", False)
		Dim useTokenInQueryString As Boolean = Me.GetBooleanArgument(additionalArguments, "UseTokenInQueryString", True)

		If String.IsNullOrWhiteSpace(dynatraceBaseUrl) Then Throw New ApplicationException("DynatraceBaseUrl has not been configured.")
		If String.IsNullOrWhiteSpace(apiToken) Then Throw New ApplicationException("DynatraceApiToken has not been configured.")

		dynatraceBaseUrl = dynatraceBaseUrl.Trim().TrimEnd("/"c)

		dt.Columns.Clear()
		dt.Rows.Clear()
		dt.Columns.Add("SourceSystem")
		dt.Columns.Add("ExternalID")
		dt.Columns.Add("ExternalReference")
		dt.Columns.Add("Summary")
		dt.Columns.Add("Severity")
		dt.Columns.Add("SuggestedPriority")
		dt.Columns.Add("DynatraceStatus")
		dt.Columns.Add("ClienteleAction")
		dt.Columns.Add("Impact")
		dt.Columns.Add("StartTimeUtc")
		dt.Columns.Add("EndTimeUtc")
		dt.Columns.Add("StartTimeUnixMs")
		dt.Columns.Add("EndTimeUnixMs")
		dt.Columns.Add("AffectedEntities")
		dt.Columns.Add("ImpactedEntities")
		dt.Columns.Add("RootCauseEntity")
		dt.Columns.Add("EvidenceDetails")
		dt.Columns.Add("ImpactAnalysis")
		dt.Columns.Add("RecentComments")
		dt.Columns.Add("ManagementZones")
		dt.Columns.Add("ProblemUrl")
		dt.Columns.Add("TicketNotes")
		If addJson Then dt.Columns.Add("Json")

		Using httpClient As New HttpClient()
			httpClient.Timeout = TimeSpan.FromSeconds(120)
			If Not useTokenInQueryString Then httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Api-Token " + apiToken)
			httpClient.DefaultRequestHeaders.Accept.Add(New System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"))

			Dim processedProblemIds As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
			Me.RetrieveProblems(dt, httpClient, dynatraceBaseUrl, apiToken, useTokenInQueryString, "OPEN", openFrom, addJson, processedProblemIds)
		End Using

		dt.AcceptChanges()
	End Sub

	Private Sub RetrieveProblems(ByVal dt As DataTable, ByVal httpClient As HttpClient, ByVal dynatraceBaseUrl As String, ByVal apiToken As String, ByVal useTokenInQueryString As Boolean, ByVal problemStatus As String, ByVal fromValue As String, ByVal addJson As Boolean, ByVal processedProblemIds As HashSet(Of String))
		Dim problemsUrl As String = dynatraceBaseUrl + "/api/v2/problems"
		Dim fields As String = "evidenceDetails,impactAnalysis,recentComments"
		Dim selector As String = "status(""" + problemStatus.ToLowerInvariant() + """),severityLevel(""AVAILABILITY"",""ERROR"",""RESOURCE_CONTENTION"",""PERFORMANCE"",""MONITORING_UNAVAILABLE"")"
		Dim nextLink As String = problemsUrl + "?pageSize=10&from=" + Uri.EscapeDataString(fromValue) + "&problemSelector=" + Uri.EscapeDataString(selector) + "&fields=" + Uri.EscapeDataString(fields)
		If useTokenInQueryString Then nextLink = nextLink + "&api-token=" + Uri.EscapeDataString(apiToken)

		Do
			Dim response As HttpResponseMessage = httpClient.GetAsync(nextLink).Result
			Dim content As String = response.Content.ReadAsStringAsync().Result
			Dim statusCode As Integer = CType(response.StatusCode, Integer)

			If Not response.IsSuccessStatusCode Then Throw New ApplicationException("ERROR calling Dynatrace Problems API (status code): " + statusCode.ToString() + " - " + response.ReasonPhrase + ". " + content)

			Dim page As JObject = JObject.Parse(content)
			Dim problemsToken As JToken = page("problems")

			If problemsToken IsNot Nothing AndAlso problemsToken.Type = JTokenType.Array Then
				For Each problem As JToken In CType(problemsToken, JArray)
					Dim problemId As String = Me.TokenText(problem("problemId"))
					If Not String.IsNullOrEmpty(problemId) AndAlso processedProblemIds.Add(problemId) Then Me.AddProblemRow(dt, problem, dynatraceBaseUrl, addJson)
				Next
			End If

			Dim nextPageKey As String = Me.TokenText(page("nextPageKey"))
			If String.IsNullOrEmpty(nextPageKey) Then
				nextLink = String.Empty
			Else
				nextLink = problemsUrl + "?nextPageKey=" + Uri.EscapeDataString(nextPageKey) + "&fields=" + Uri.EscapeDataString(fields)
				If useTokenInQueryString Then nextLink = nextLink + "&api-token=" + Uri.EscapeDataString(apiToken)
			End If
		Loop Until String.IsNullOrEmpty(nextLink)
	End Sub

	Private Sub AddProblemRow(ByVal dt As DataTable, ByVal problem As JToken, ByVal dynatraceBaseUrl As String, ByVal addJson As Boolean)
		Dim problemId As String = Me.TokenText(problem("problemId"))
		Dim displayId As String = Me.TokenText(problem("displayId"))
		Dim title As String = Me.TokenText(problem("title"))
		Dim severity As String = Me.TokenText(problem("severityLevel"))
		Dim suggestedPriority As String = Me.MapPriority(severity)
		If suggestedPriority <> "P1" AndAlso suggestedPriority <> "P2" Then Return
		Dim status As String = Me.TokenText(problem("status"))
		Dim impact As String = Me.TokenText(problem("impactLevel"))
		Dim startTimeUnixMs As Long = Me.TokenLong(problem("startTime"), -1L)
		Dim endTimeUnixMs As Long = Me.TokenLong(problem("endTime"), -1L)
		Dim affectedEntities As String = Me.FormatEntities(problem("affectedEntities"))
		Dim impactedEntities As String = Me.FormatEntities(problem("impactedEntities"))
		Dim rootCauseEntity As String = Me.FormatEntity(problem("rootCauseEntity"))
		Dim evidenceDetails As String = Me.FormatEvidence(problem("evidenceDetails"))
		Dim impactAnalysis As String = Me.FormatImpacts(problem("impactAnalysis"))
		Dim recentComments As String = Me.FormatComments(problem("recentComments"))
		Dim managementZones As String = Me.FormatNamedItems(problem("managementZones"))
		Dim action As String = If(String.Equals(status, "CLOSED", StringComparison.OrdinalIgnoreCase), "RESOLVE", "CREATE_OR_UPDATE")
		Dim problemUrl As String = dynatraceBaseUrl + "/ui/apps/dynatrace.classic.problems/#problems/problemdetails;pid=" + Uri.EscapeDataString(problemId)
		Dim ticketNotes As String = Me.BuildTicketNotes(displayId, severity, impact, status, affectedEntities, impactedEntities, rootCauseEntity, evidenceDetails, impactAnalysis, recentComments, problemUrl)

		Dim newRow As DataRow = dt.NewRow()
		newRow("SourceSystem") = "Dynatrace"
		newRow("ExternalID") = problemId
		newRow("ExternalReference") = displayId
		newRow("Summary") = title
		newRow("Severity") = severity
		newRow("SuggestedPriority") = suggestedPriority
		newRow("DynatraceStatus") = status
		newRow("ClienteleAction") = action
		newRow("Impact") = impact
		newRow("StartTimeUtc") = Me.UnixMillisecondsToUtcText(startTimeUnixMs)
		newRow("EndTimeUtc") = Me.UnixMillisecondsToUtcText(endTimeUnixMs)
		newRow("StartTimeUnixMs") = If(startTimeUnixMs >= 0L, startTimeUnixMs.ToString(), String.Empty)
		newRow("EndTimeUnixMs") = If(endTimeUnixMs >= 0L, endTimeUnixMs.ToString(), String.Empty)
		newRow("AffectedEntities") = affectedEntities
		newRow("ImpactedEntities") = impactedEntities
		newRow("RootCauseEntity") = rootCauseEntity
		newRow("EvidenceDetails") = evidenceDetails
		newRow("ImpactAnalysis") = impactAnalysis
		newRow("RecentComments") = recentComments
		newRow("ManagementZones") = managementZones
		newRow("ProblemUrl") = problemUrl
		newRow("TicketNotes") = ticketNotes
		If addJson Then newRow("Json") = problem.ToString(Formatting.None)
		dt.Rows.Add(newRow)
	End Sub

	Private Function MapPriority(ByVal severity As String) As String
		Select Case severity.ToUpperInvariant()
			Case "AVAILABILITY"
				Return "P1"
			Case "ERROR"
				Return "P2"
			Case "RESOURCE_CONTENTION"
				Return "P2"
			Case "PERFORMANCE"
				Return "P2"
			Case "MONITORING_UNAVAILABLE"
				Return "P2"
			Case "CUSTOM_ALERT"
				Return "P3"
			Case "INFO"
				Return "P4"
			Case Else
				Return "P3"
		End Select
	End Function

	Private Function BuildTicketNotes(ByVal displayId As String, ByVal severity As String, ByVal impact As String, ByVal status As String, ByVal affectedEntities As String, ByVal impactedEntities As String, ByVal rootCauseEntity As String, ByVal evidenceDetails As String, ByVal impactAnalysis As String, ByVal recentComments As String, ByVal problemUrl As String) As String
		Dim notes As New StringBuilder()
		notes.AppendLine("Dynatrace problem: " + displayId)
		notes.AppendLine("Status: " + status)
		notes.AppendLine("Severity: " + severity)
		notes.AppendLine("Impact: " + impact)
		If Not String.IsNullOrEmpty(rootCauseEntity) Then notes.AppendLine("Root cause: " + rootCauseEntity)
		If Not String.IsNullOrEmpty(affectedEntities) Then notes.AppendLine("Affected entities: " + affectedEntities)
		If Not String.IsNullOrEmpty(impactedEntities) Then notes.AppendLine("Impacted entities: " + impactedEntities)
		If Not String.IsNullOrEmpty(evidenceDetails) Then notes.AppendLine("Evidence: " + evidenceDetails)
		If Not String.IsNullOrEmpty(impactAnalysis) Then notes.AppendLine("Impact analysis: " + impactAnalysis)
		If Not String.IsNullOrEmpty(recentComments) Then notes.AppendLine("Recent comments: " + recentComments)
		notes.AppendLine("Dynatrace URL: " + problemUrl)
		Return notes.ToString().Trim()
	End Function

	Private Function FormatEntities(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each entity As JToken In CType(token, JArray)
			Dim value As String = Me.FormatEntity(entity)
			If Not String.IsNullOrEmpty(value) Then values.Add(value)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatEntity(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim name As String = Me.TokenText(token("name"))
		Dim entityType As String = Me.TokenText(token.SelectToken("entityId.type"))
		Dim entityId As String = Me.TokenText(token.SelectToken("entityId.id"))
		If String.IsNullOrEmpty(name) Then name = entityId
		If String.IsNullOrEmpty(entityType) Then Return name
		If String.IsNullOrEmpty(name) Then Return entityType
		Return name + " [" + entityType + ":" + entityId + "]"
	End Function

	Private Function FormatEvidence(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim details As JToken = token("details")
		If details Is Nothing OrElse details.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each evidence As JToken In CType(details, JArray)
			Dim displayName As String = Me.TokenText(evidence("displayName"))
			Dim evidenceType As String = Me.TokenText(evidence("evidenceType"))
			Dim entity As String = Me.FormatEntity(evidence("entity"))
			Dim rootCauseRelevant As String = Me.TokenText(evidence("rootCauseRelevant"))
			Dim value As String = displayName
			If Not String.IsNullOrEmpty(evidenceType) Then value = value + " (" + evidenceType + ")"
			If Not String.IsNullOrEmpty(entity) Then value = value + " - " + entity
			If String.Equals(rootCauseRelevant, "True", StringComparison.OrdinalIgnoreCase) Then value = value + " [Root cause relevant]"
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatImpacts(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim impacts As JToken = token("impacts")
		If impacts Is Nothing OrElse impacts.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each impact As JToken In CType(impacts, JArray)
			Dim impactType As String = Me.TokenText(impact("impactType"))
			Dim entity As String = Me.FormatEntity(impact("impactedEntity"))
			Dim users As String = Me.TokenText(impact("estimatedAffectedUsers"))
			Dim value As String = impactType
			If Not String.IsNullOrEmpty(entity) Then value = value + " - " + entity
			If Not String.IsNullOrEmpty(users) Then value = value + " - estimated users: " + users
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatComments(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Dim comments As JToken = token("comments")
		If comments Is Nothing OrElse comments.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each comment As JToken In CType(comments, JArray)
			Dim author As String = Me.TokenText(comment("authorName"))
			Dim commentText As String = Me.TokenText(comment("content"))
			Dim createdAt As String = Me.UnixMillisecondsToUtcText(Me.TokenLong(comment("createdAtTimestamp"), -1L))
			Dim value As String = commentText
			If Not String.IsNullOrEmpty(author) Then value = author + ": " + value
			If Not String.IsNullOrEmpty(createdAt) Then value = "[" + createdAt + "] " + value
			If Not String.IsNullOrEmpty(value) Then values.Add(value.Trim())
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function FormatNamedItems(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type <> JTokenType.Array Then Return String.Empty
		Dim values As New List(Of String)()
		For Each item As JToken In CType(token, JArray)
			Dim name As String = Me.TokenText(item("name"))
			If Not String.IsNullOrEmpty(name) Then values.Add(name)
		Next
		Return String.Join("; ", values.ToArray())
	End Function

	Private Function TokenText(ByVal token As JToken) As String
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return String.Empty
		Return token.ToString()
	End Function

	Private Function TokenLong(ByVal token As JToken, ByVal defaultValue As Long) As Long
		If token Is Nothing OrElse token.Type = JTokenType.Null Then Return defaultValue
		Dim value As Long = defaultValue
		If Long.TryParse(token.ToString(), value) Then Return value
		Return defaultValue
	End Function

	Private Function UnixMillisecondsToUtcText(ByVal milliseconds As Long) As String
		If milliseconds < 0L Then Return String.Empty
		Return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss")
	End Function

	Private Function GetArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As String) As String
		If additionalArguments IsNot Nothing AndAlso additionalArguments.ContainsKey(argumentName) AndAlso additionalArguments(argumentName) IsNot Nothing Then Return Convert.ToString(additionalArguments(argumentName)).Trim()
		Return defaultValue
	End Function

	Private Function GetBooleanArgument(ByVal additionalArguments As SortedList, ByVal argumentName As String, ByVal defaultValue As Boolean) As Boolean
		Dim value As String = Me.GetArgument(additionalArguments, argumentName, defaultValue.ToString())
		Dim parsedValue As Boolean = defaultValue
		If Boolean.TryParse(value, parsedValue) Then Return parsedValue
		If value = "1" Then Return True
		If value = "0" Then Return False
		Return defaultValue
	End Function

End Class
