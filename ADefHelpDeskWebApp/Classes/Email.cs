//
// ADefHelpDesk.com
// Copyright (c) 2024
// by Michael Washington
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions 
// of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED 
// TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL 
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
//
//
using AdefHelpDeskBase.Models;
using System;
using System.Collections.Generic;
using System.Text;

namespace ADefHelpDeskWebApp.Classes
{
    class Email
    {
        public Email()
        {
        }

        /// <summary>Set by tests only: receives (to, subject, body) instead of sending.</summary>
        internal static Action<string, string, string> TestSink;

        /// <summary>Set by tests only: receives (to, fromName, subject, body) and returns the error, or "".</summary>
        internal static Func<string, string, string, string, System.Threading.Tasks.Task<string>> TestSinkAsync;

        /// <summary>
        /// The longest one send may take. It must stay well below the time the outbox holds an email
        /// for (Outbox.LeaseMinutes), otherwise another server could send the same email again.
        /// </summary>
        internal static TimeSpan SendTimeout = TimeSpan.FromSeconds(60);

        #region public static async Task<string> SendMailWithNameAsync(string DefaultConnection, string MailTo, string MailToDisplayName, string FromDisplayName, string Header, string Subject, string Body)
        /// <summary>
        /// Sends one email with a sender display name (the configured from-address is kept,
        /// so existing SMTP rules keep working) and waits for the result.
        /// Returns "" when the server accepted it, otherwise the error. It never throws.
        /// </summary>
        public static async System.Threading.Tasks.Task<string> SendMailWithNameAsync(string DefaultConnection, string MailTo, string MailToDisplayName, string FromDisplayName, string Header, string Subject, string Body)
        {
            // Tests replace the sender so that no SMTP server is needed
            if (TestSinkAsync != null)
            {
                return await TestSinkAsync(MailTo, FromDisplayName, Subject, Body);
            }

            try
            {
                GeneralSettings settings = new GeneralSettings(DefaultConnection);

                if (settings.SMTPServer.Trim().Length == 0 || settings.SMTPFromEmail.Trim().Length == 0)
                {
                    return "Error: Cannot send email - SMTP server or from-address not set";
                }

                string host = settings.SMTPServer.Trim();
                int port = 25;
                int portPos = host.IndexOf(":");
                if (portPos > -1)
                {
                    port = Int32.Parse(host.Substring(portPos + 1));
                    host = host.Substring(0, portPos);
                }

                using var message = new System.Net.Mail.MailMessage(
                    new System.Net.Mail.MailAddress(settings.SMTPFromEmail, string.IsNullOrWhiteSpace(FromDisplayName) ? settings.SMTPFromEmail : FromDisplayName),
                    new System.Net.Mail.MailAddress(MailTo, MailToDisplayName ?? ""));

                message.SubjectEncoding = Encoding.UTF8;
                message.BodyEncoding = Encoding.UTF8;
                message.Subject = (Subject ?? "").Trim();
                message.IsBodyHtml = true;
                message.Body = Body ?? "";

                if (!string.IsNullOrEmpty(Header))
                {
                    message.Headers.Add("In-Reply-To", $"ADefHelpDesk-{Header}");
                }

                message.AlternateViews.Add(System.Net.Mail.AlternateView.CreateAlternateViewFromString(Utility.ConvertToText(Body ?? ""), null, "text/plain"));
                message.AlternateViews.Add(System.Net.Mail.AlternateView.CreateAlternateViewFromString(Body ?? "", null, "text/html"));

                using var smtpClient = new System.Net.Mail.SmtpClient(host, port);

                switch (settings.SMTPAuthendication)
                {
                    case "1":
                        // basic
                        if (settings.SMTPUserName != "" & settings.SMTPPassword != "")
                        {
                            smtpClient.UseDefaultCredentials = false;
                            smtpClient.Credentials = new System.Net.NetworkCredential(settings.SMTPUserName, settings.SMTPPassword);
                        }
                        break;
                    case "2":
                        // NTLM
                        smtpClient.UseDefaultCredentials = true;
                        break;
                }

                smtpClient.EnableSsl = settings.SMTPSecure;

                // SmtpClient.Timeout does not apply to the async methods, so the limit is set here
                using var timeout = new System.Threading.CancellationTokenSource(SendTimeout);

                try
                {
                    await smtpClient.SendMailAsync(message, timeout.Token).WaitAsync(SendTimeout + TimeSpan.FromSeconds(15));
                }
                catch (Exception ex) when (timeout.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
                {
                    return $"Error: the mail server did not answer within {(int)SendTimeout.TotalSeconds} seconds";
                }

                return "";
            }
            catch (Exception ex)
            {
                string error = ex.InnerException == null ? ex.Message : string.Concat(ex.Message, " ", ex.InnerException.Message);
                return string.IsNullOrEmpty(error) ? "Error: the email could not be sent" : error;
            }
        }
        #endregion

        #region public static string SendMail(bool SendAsync, string DefaultConnection, string MailTo, string MailToDisplayName, string Cc, string Bcc, string ReplyTo, string Header, string Subject, string Body)
        public static string SendMail(bool SendAsync, string DefaultConnection, string MailTo, string MailToDisplayName, string Cc, string Bcc, string ReplyTo, string Header, string Subject, string Body)
        {
            // Tests replace the sender so that no SMTP server is needed
            if (TestSink != null)
            {
                TestSink(MailTo, Subject, Body);
                return "";
            }

            GeneralSettings GeneralSettings = new GeneralSettings(DefaultConnection);

            if (GeneralSettings.SMTPServer.Trim().Length == 0)
            {
                return "Error: Cannot send email - SMTPServer not set";
            }

            string[] arrAttachments = new string[0];

            return SendMail(SendAsync, DefaultConnection, 
                GeneralSettings.SMTPFromEmail, MailTo, MailToDisplayName,
                Cc, Bcc, ReplyTo, Header, System.Net.Mail.MailPriority.Normal, 
                Subject, Encoding.UTF8, Body, arrAttachments, "", "", "", "", 
                GeneralSettings.SMTPSecure);
        }
        #endregion

        #region private static string SendMail(bool SendAsync,string DefaultConnection, string MailFrom, string MailTo, string MailToDisplayName, string Cc, string Bcc, string ReplyTo, string Header, System.Net.Mail.MailPriority Priority, string Subject, Encoding BodyEncoding, string Body, string[] Attachment, string SMTPServer, string SMTPAuthentication, string SMTPUsername, string SMTPPassword, bool SMTPEnableSSL)
        private static string SendMail(bool SendAsync, string DefaultConnection, string MailFrom, string MailTo, string MailToDisplayName, string Cc, string Bcc, string ReplyTo, string Header, System.Net.Mail.MailPriority Priority, 
            string Subject, Encoding BodyEncoding, string Body, string[] Attachment, string SMTPServer, string SMTPAuthentication, string SMTPUsername, string SMTPPassword, bool SMTPEnableSSL)
        {
            string strSendMail = "";
            GeneralSettings GeneralSettings = new GeneralSettings(DefaultConnection);

            // SMTP server configuration
            if (SMTPServer == "")
            {
                SMTPServer = GeneralSettings.SMTPServer;

                if(SMTPServer.Trim().Length == 0)
                {
                    return "Error: Cannot send email - SMTPServer not set";
                }
            }

            if (SMTPAuthentication == "")
            {
                SMTPAuthentication = GeneralSettings.SMTPAuthendication;
            }

            if (SMTPUsername == "")
            {
                SMTPUsername = GeneralSettings.SMTPUserName;
            }

            if (SMTPPassword == "")
            {
                SMTPPassword = GeneralSettings.SMTPPassword;
            }

            MailTo = MailTo.Replace(";", ",");
            Cc = Cc.Replace(";", ",");
            Bcc = Bcc.Replace(";", ",");

            System.Net.Mail.MailMessage objMail = null;
            try
            {
                System.Net.Mail.MailAddress SenderMailAddress = new System.Net.Mail.MailAddress(MailFrom, MailFrom);
                System.Net.Mail.MailAddress RecipientMailAddress = new System.Net.Mail.MailAddress(MailTo, MailToDisplayName);

                objMail = new System.Net.Mail.MailMessage(SenderMailAddress, RecipientMailAddress);

                if (Cc != "")
                {
                    objMail.CC.Add(Cc);
                }
                if (Bcc != "")
                {
                    objMail.Bcc.Add(Bcc);
                }

                if (ReplyTo != string.Empty)
                {
                    objMail.ReplyToList.Add(new System.Net.Mail.MailAddress(ReplyTo));
                }

                objMail.Priority = (System.Net.Mail.MailPriority)Priority;
                objMail.IsBodyHtml = IsHTMLMail(Body);
                objMail.Headers.Add("In-Reply-To", $"ADefHelpDesk-{Header}");

                foreach (string myAtt in Attachment)
                {
                    if (myAtt != "") objMail.Attachments.Add(new System.Net.Mail.Attachment(myAtt));
                }

                // message
                objMail.SubjectEncoding = BodyEncoding;
                objMail.Subject = Subject.Trim();
                objMail.BodyEncoding = BodyEncoding;

                System.Net.Mail.AlternateView PlainView = 
                    System.Net.Mail.AlternateView.CreateAlternateViewFromString(Utility.ConvertToText(Body),
                    null, "text/plain");

                objMail.AlternateViews.Add(PlainView);

                //if body contains html, add html part
                if (IsHTMLMail(Body))
                {
                    System.Net.Mail.AlternateView HTMLView = 
                        System.Net.Mail.AlternateView.CreateAlternateViewFromString(Body, null, "text/html");

                    objMail.AlternateViews.Add(HTMLView);
                }
            }

            catch (Exception objException)
            {
                // Problem creating Mail Object
                strSendMail = MailTo + ": " + objException.Message;

                // Log Error to the System Log
                Log.InsertSystemLog(DefaultConnection, Constants.EmailError, "", strSendMail);
            }

            if (objMail != null)
            {
                // external SMTP server alternate port
                int? SmtpPort = null;
                int portPos = SMTPServer.IndexOf(":");
                if (portPos > -1)
                {
                    SmtpPort = Int32.Parse(SMTPServer.Substring(portPos + 1, SMTPServer.Length - portPos - 1));
                    SMTPServer = SMTPServer.Substring(0, portPos);
                }

                System.Net.Mail.SmtpClient smtpClient = new System.Net.Mail.SmtpClient();

                if (SMTPServer != "")
                {
                    smtpClient.Host = SMTPServer;
                    smtpClient.Port = (SmtpPort == null) ? (int)25 : (Convert.ToInt32(SmtpPort));

                    switch (SMTPAuthentication)
                    {
                        case "":
                        case "0":
                            // anonymous
                            break;
                        case "1":
                            // basic
                            if (SMTPUsername != "" & SMTPPassword != "")
                            {
                                smtpClient.UseDefaultCredentials = false;
                                smtpClient.Credentials = new System.Net.NetworkCredential(SMTPUsername, SMTPPassword);
                            }

                            break;
                        case "2":
                            // NTLM
                            smtpClient.UseDefaultCredentials = true;
                            break;
                    }
                }
                smtpClient.EnableSsl = SMTPEnableSSL;

                try
                {
                    if (SendAsync) // Send Email using SendAsync
                    {
                        // Set the method that is called back when the send operation ends.
                        smtpClient.SendCompleted += SmtpClient_SendCompleted;

                        // Send the email
                        DTOMailMessage objDTOMailMessage = new DTOMailMessage();
                        objDTOMailMessage.DefaultConnection = DefaultConnection;
                        objDTOMailMessage.MailMessage = objMail;

                        smtpClient.SendAsync(objMail, objDTOMailMessage);
                        strSendMail = "";
                    }
                    else // Send email and wait for response
                    {
                        smtpClient.Send(objMail);
                        strSendMail = "";

                        // Log the Email
                        LogEmail(DefaultConnection, objMail);

                        objMail.Dispose();
                        smtpClient.Dispose();
                    }
                }
                catch (Exception objException)
                {
                    // mail configuration problem
                    if (!(objException.InnerException == null))
                    {
                        strSendMail = string.Concat(objException.Message, Environment.NewLine, objException.InnerException.Message);
                    }
                    else
                    {
                        strSendMail = objException.Message;
                    }

                    // Log Error to the System Log
                    Log.InsertSystemLog(DefaultConnection, Constants.EmailError, "", strSendMail);
                }
            }

            return strSendMail;
        }
        #endregion

        #region private static void SmtpClient_SendCompleted(object sender, System.ComponentModel.AsyncCompletedEventArgs e)
        private static void SmtpClient_SendCompleted(object sender, System.ComponentModel.AsyncCompletedEventArgs e)
        {
            // Get the DTOMailMessage object 
            DTOMailMessage objDTOMailMessage = (DTOMailMessage)e.UserState;
            System.Net.Mail.SmtpClient objSmtpClient = (System.Net.Mail.SmtpClient)sender;

            // Get MailMessage
            System.Net.Mail.MailMessage objMailMessage = objDTOMailMessage.MailMessage;

            if (e.Error != null)
            {
                // Log to the System Log
                Log.InsertSystemLog(
                    objDTOMailMessage.DefaultConnection,
                    Constants.EmailError, "",
                    $"Error: {e.Error.GetBaseException().Message} - To: {objMailMessage.To} Subject: {objMailMessage.Subject}");
            }
            else
            {
                // Log the Email
                LogEmail(objDTOMailMessage.DefaultConnection, objMailMessage);

                objMailMessage.Dispose();
                objSmtpClient.Dispose();
            }
        }
        #endregion

        #region IsHTMLMail
        public static bool IsHTMLMail(string Body)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(Body, "<[^>]*>");
        }
        #endregion

        #region private static void LogEmail(DTOMailMessage objDTOMailMessage, System.Net.Mail.MailMessage objMailMessage)
        private static void LogEmail(string DefaultConnection, System.Net.Mail.MailMessage objMailMessage)
        {
            // Loop through all recepients
            foreach (var item in objMailMessage.To)
            {
                // Log to the System Log
                Log.InsertSystemLog(
                    DefaultConnection,
                    Constants.EmailSent, "",
                    $"To: {item.DisplayName} ({item.Address}) Subject: {objMailMessage.Subject}");
            }
        } 
        #endregion
    }
}
