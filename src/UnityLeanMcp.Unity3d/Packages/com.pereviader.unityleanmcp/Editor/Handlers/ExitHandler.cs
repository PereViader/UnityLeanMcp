using System.IO;
using UnityEngine;

namespace UnityLeanMcp
{
    internal class ExitHandler : ICommandHandler
    {
        public CommandExecutionTarget ExecutionTarget => CommandExecutionTarget.MainThread;
        public bool IsMutating => false;
        public bool RequiresCompilationSettled => false;
        public bool IsExitCommand => true;

        public void Handle(string payload, StreamWriter writer)
        {
            writer.WriteLine("EXITING");
            writer.Flush();
            Debug.Log("UnityLeanMcp: Shutdown requested via socket. Exiting immediately.");
            // UnityLeanMcpServer invokes EditorApplication.Exit(0) immediately after
            // signaling the requesting worker's dispatch completion event.
            UnityLeanMcpServer.StopServer();
        }
    }
}
