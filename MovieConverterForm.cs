using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Instrumentation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;

using BizHawk.Client.Common;
using BizHawk.Client.EmuHawk;
using BizHawk.Common;
using BizHawk.Common.StringExtensions;
using BizHawk.Emulation.Common;

namespace MyTool
{
	[ExternalTool("Tasproj Converter")]
	internal class MovieConverterForm : ToolFormBase, IExternalToolForm, IToolFormAutoConfig
	{
		protected override string WindowTitleStatic => "MyTool";

		private MenuStrip MainToolStrip;

		// my controls
		private Label inputFilenameLabel;
		private Label outputFilenameLabel;
		private Button chooseInputButton;
		private Button chooseOutputButton;
		private Button convertButton;
		private CheckBox fastConvertBox;
		private Label statusLabel;

		// state
		private string _inputFile = "";
		private string _outputFile = "";

		[RequiredService]
		private IEmulator _emulator { get; set; } = null!;

		[RequiredApi]
		private IJoypadApi _inputApi { get; set; } = null!;

		public MovieConverterForm()
		{
			SuspendLayout();
			Controls.Add(inputFilenameLabel = new Label { AutoSize = true, Text = "Input file: ", Top = 24, Left = 5 });
			Controls.Add(outputFilenameLabel = new Label { AutoSize = true, Text = "Output file: ", Top = 42, Left = 5 });
			Controls.Add(chooseInputButton = new Button { Text = "Choose input file", Top = 64, Left = 10, Width = 100 });
			Controls.Add(chooseOutputButton = new Button { Text = "Choose output file", Top = 64, Left = 120, Width = 100 });
			Controls.Add(convertButton = new Button { Text = "Convert", Top = 88, Left = 10 });
			Controls.Add(fastConvertBox = new CheckBox { Text = "Fast convert branches", AutoSize = true, Top = 110, Left = 10 });
			Controls.Add(statusLabel = new Label { AutoSize = true, Text = "", Top = 132, Left = 5 });
			Controls.Add(new Label()
			{
				AutoSize = true,
				Top = 154,
				Left = 5,
				Text = "Instructions:"
					+ "\n1) Open the game your movie is for."
					+ "\n2) If the new version of EmuHawk includes new settings for this core, set them appropriately. (E.g. for melonDS: touch interpolation -> false)"
					+ "\n3) Choose the movie to be converted as \"input file\"."
					+ "\n4) Choose where you want to save the new, converted movie as \"output file\"."
					+ "\n5) If you have branches, \"fast convert branches\" will make them all be on frame 0. Disable if that's not OK."
					+ "\n6) Click convert. Wait."
					+ "\n7) If not using \"fast convert branches\", wait some more. Wait until it says \"Done\""
			});
			fastConvertBox.Checked = true;

			this.Width = 340;

			chooseInputButton.Click += ChooseInput;
			chooseOutputButton.Click += ChooseOutput;
			convertButton.Click += Convert;

			// IToolFormAutoConfig
			MainToolStrip = new();
			MainToolStrip.Items.Add(new ToolStripMenuItem("Settings"));
			Controls.Add(MainToolStrip);

			ResumeLayout(performLayout: false);
			PerformLayout();
		}

		protected override void OnFormClosing(FormClosingEventArgs e)
		{
			base.OnFormClosing(e);
			writer?.Abort();
		}
		

		private void ChooseInput(object sender, EventArgs e)
		{
			OpenFileDialog ofd = new()
			{
				InitialDirectory = Config!.PathEntries.MovieAbsolutePath(),
				DefaultExt = "tasproj",
				Filter = "TasProject (tasproj)|*.tasproj",
			};
			if (ofd.ShowDialog() != DialogResult.Cancel)
			{
				_inputFile = ofd.FileName;
				inputFilenameLabel.Text = $"Input file: {_inputFile}";
			}
		}

		private void ChooseOutput(object sender, EventArgs e)
		{
			SaveFileDialog sfd = new()
			{
				InitialDirectory = Config!.PathEntries.MovieAbsolutePath(),
				DefaultExt = "tasproj",
				Filter = "TasProject (tasproj)|*.tasproj",
			};
			if (sfd.ShowDialog() != DialogResult.Cancel)
			{
				_outputFile = sfd.FileName;
				outputFilenameLabel.Text = $"Output file: {_outputFile}";
			}
		}

		private void SetStatus(string status)
		{
			statusLabel.Text = status;
			Refresh();
		}

		private IMovieController ControllerFromKey(string key)
		{
			string simpleKey = key.Substring(key.IndexOf('#') + 1).Replace("#", "");
			string[] keys = simpleKey.Replace("#", "").Split(new char[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
			ControllerDefinition d = new("keyed controller");
			foreach (var k in keys)
			{
				if (_emulator.ControllerDefinition.BoolButtons.Contains(k))
				{
					d.BoolButtons.Add(k);
				}
				else if (_emulator.ControllerDefinition.Axes.ContainsKey(k))
				{
					d.Axes.Add(k, _emulator.ControllerDefinition.Axes[k]);
				}
				else
				{
					MessageBox.Show("Unexpected button name in movie file: " + k);
				}
			}

			return MovieSession.GenerateMovieController(d.MakeImmutable(), key); // doesn't need key?
		}

		// Ripped from TAStudio
		private Dictionary<string, RollColumn> GetColumnsByCopyingTAStudioLogic()
		{
			IEnumerable<(string Name, string Mnemonic, int MaxLength)> MnemonicMap()
			{
				if (MovieSession.MovieController.Definition.MnemonicsCache is null)
					throw new InvalidOperationException("Can't build mnemonic map with empty mnemonics cache");

				foreach (var playerControls in MovieSession.MovieController.Definition.ControlsOrdered)
				{
					foreach ((string name, AxisSpec? axisSpec) in playerControls)
					{
						if (axisSpec.HasValue)
						{
							string mnemonic = Bk2MnemonicLookup.LookupAxis(name, _emulator.SystemId);
							yield return (name, mnemonic, axisSpec.Value.MaxDigits);
						}
						else
						{
							yield return (name, MovieSession.MovieController.Definition.MnemonicsCache[name].ToString(), 1);
						}
					}
				}
			}

			string[] N64CButtonSuffixes = { " C Up", " C Down", " C Left", " C Right" };
			Dictionary<string, RollColumn> cols = new();
			foreach ((string name, string mnemonic0, int maxLength) in MnemonicMap())
			{
				var mnemonic = _emulator.SystemId is VSystemID.Raw.N64 && N64CButtonSuffixes.Any(name.EndsWithOrdinal)
					? $"c{mnemonic0.ToUpperInvariant()}" // prepend 'c' to differentiate from L/R buttons -- this only affects the column headers
					: mnemonic0;

				cols[name] = new(
					name: name,
					verticalWidth: (Math.Max(maxLength, mnemonic.Length) * 6) + 14,
					horizontalHeight: (maxLength * 6) + 14,
					text: mnemonic)
				{
					Rotatable = MovieSession.MovieController.Definition.Axes.ContainsKey(name),
				};
			}

			return cols;
		}

		string inputKey = "";
		List<string> convertInputs(TextReader tr, bool isBranch = false)
		{
			List<string> inputList = new();
			string line = "";
			if (!isBranch)
			{
				while (!line.StartsWith("LogKey:"))
					line = tr.ReadLine();
				inputKey = line.Trim();
			}
			line = tr.ReadLine();
			while (!string.IsNullOrEmpty(line) && !line.Contains("[/Input]"))
			{
				inputList.Add(line);
				line = tr.ReadLine();
			}
			// Convert input lines.
			IMovieController inputController = ControllerFromKey(inputKey);
			List<string> newInputList = new();
			foreach (string input in inputList)
			{
				inputController.SetFromMnemonic(input);
				MovieSession.MovieController.SetFrom(inputController);
				newInputList.Add(Bk2LogEntryGenerator.GenerateLogEntry(MovieSession.MovieController));
			}
			return newInputList;
		}

		ZipStateSaver? writer = null;
		void CopyLump(BinaryStateLump lump, ZipStateSaver writer, ZipStateLoader copyFrom)
		{
			copyFrom.GetLump(lump, false, (br) => 
			{
				writer.PutLump(lump, (s) =>
				{
					br.BaseStream.CopyTo(s);
				}, true);
			});
		}

		IndexedStateLump nheader = new(BinaryStateLump.BranchHeader);
		IndexedStateLump ncore = new(BinaryStateLump.BranchCoreData);
		IndexedStateLump ninput = new(BinaryStateLump.BranchInputLog);
		IndexedStateLump nframebuffer = new(BinaryStateLump.BranchFrameBuffer);
		IndexedStateLump ncoreframebuffer = new(BinaryStateLump.BranchCoreFrameBuffer);
		IndexedStateLump nmarkers = new(BinaryStateLump.BranchMarkers);
		IndexedStateLump nusertext = new(BinaryStateLump.BranchUserText);
		int bnum = 0;

		private static int DivergentPoint(List<string> currentLog, List<string> newLog, int checkUpTo)
		{
			int max = Math.Min(newLog.Count, currentLog.Count);
			if (max > checkUpTo)
				max = checkUpTo;

			for (int i = 0; i < max; i++)
			{
				if (newLog[i] != currentLog[i])
				{
					return i;
				}
			}

			if (newLog.Count != currentLog.Count)
				return max;

			return -1;
		}


		private List<List<string>> _branchInputs = new();
		private class StateThing
		{
			public class SM
			{
				public int frame;
				public int branch;
			}

			public byte[]? stateToLoad;
			public List<SM> statesToMake = new();
			public int endFrame;
		}
		private List<StateThing> _statesForBranches = new();

		void HandleColumnChanges(JsonArray colElements)
		{
			Dictionary<string, JsonNode> colMap = new();
			foreach (JsonNode? col in colElements)
			{
				if (col!["Name"] == null) throw new Exception("Invalid client settings in movie.");
				if (col["Text"] == null) throw new Exception("Invalid client settings in movie.");
				string? name = (string)col["Name"]!;
				if (name != "CursorColumn" && name != "FrameColumn" && name != null)
					colMap[name] = col;
			}
					
			Dictionary<string, RollColumn> currentCoreCols = GetColumnsByCopyingTAStudioLogic();
			foreach (var kvp in currentCoreCols)
			{
				// if not already in colMap, add.
				if (!colMap.ContainsKey(kvp.Key))
				{
					RollColumn c = kvp.Value;
					JsonObject jc = new JsonObject();
					jc["VerticalWidth"] = c.VerticalWidth;
					jc["HorizontalHeight"] = c.HorizontalHeight;
					jc["Width"] = c.Width;
					jc["Left"] = c.Left;
					jc["Right"] = c.Right;
					jc["Name"] = c.Name;
					jc["Text"] = c.Text;
					jc["Visible"] = c.Visible;
					jc["Emphasis"] = c.Emphasis;
					jc["Rotatable"] = c.Rotatable;
					colElements.Add(jc);
				}
			}

			foreach (var kvp in colMap)
			{
				// if not in current, remove
				if (!currentCoreCols.ContainsKey(kvp.Key))
					colElements.Remove(colElements.First(n => (string)n!["Name"]! == kvp.Key));
			}
		}

		private void Convert(object sender, EventArgs e)
		{
			if (!File.Exists(_inputFile))
			{
				MessageBox.Show("Input file does not exist.");
				return;
			}

			if (Tools.IsLoaded<TAStudio>())
				Tools.Close<TAStudio>();
			if (Tools.IsLoaded<TAStudio>())
				return;

			ZipStateLoader loader = ZipStateLoader.LoadAndDetect(_inputFile, true);
			int minorVersion = -1;
			int majorVersion = -1;
			loader.GetLump(BinaryStateLump.BizVersion, true, (tr) =>
			{
				string line = tr.ReadLine();
				if (line.StartsWith("GIT "))
				{
					majorVersion = 2;
					minorVersion = 11;
				}
				else
				{
					if (!line.StartsWith("Version "))
						throw new Exception($"Invalid BizHawk version. {line.Trim()}");
					int indexStart = 8;
					int indexEnd = line.IndexOf('.', indexStart);
					majorVersion = int.Parse(line.Substring(indexStart, indexEnd - indexStart));
					indexStart = indexEnd + 1;
					indexEnd = line.IndexOf('.', indexStart);
					if (indexEnd == -1)
						minorVersion = 0;
					else
						minorVersion = int.Parse(line.Substring(indexStart, indexEnd - indexStart));
				}
			});
			
			if (majorVersion != 2)
				throw new Exception("Unknown BizHawk version.");

			// Get core from Header, and from current client
			SetStatus("Validating game.");
			bool abort = false;
			loader.GetLump(BinaryStateLump.Movieheader, true, (tr) =>
			{
				string line = "";
				while (!line.StartsWith("SHA1 "))
					line = tr.ReadLine();
				line = line.Substring(5).Trim();
				if (line != Game.Hash)
				{
					MessageBox.Show("You must load the game that the movie was made for first!");
					abort = true;
				}
			});
			if (abort) return;

			// We have to make a temporary .bk2 movie, to ensure we have a valid state on frame 0.
			// Before doing that, we have to check the sync settings.
			SetStatus("Checking sync settings");
			SettingsAdapter sa = new(_emulator, () => true, (_) => { }, () => true, (_) => { });
			JsonNode? syncSettingsToWrite = null;
			bool modifiedSyncSettings = false;
			if (sa.HasSyncSettings)
			{
				JsonNode currentSyncSettings = JsonNode.Parse(ConfigService.SaveWithType(sa.GetSyncSettings()))!;
				JsonNode movieSyncSettings = null!;
				bool movieHasSync = loader.GetLump(BinaryStateLump.SyncSettings, false, (tr) =>
				{
					movieSyncSettings = JsonNode.Parse(tr.ReadToEnd())!;
				});
				if (movieHasSync)
				{
					// Check for added settings
					foreach (var kvp in currentSyncSettings["o"]!.AsObject())
					{
						if (!movieSyncSettings["o"]!.AsObject().ContainsKey(kvp.Key))
						{
							movieSyncSettings["o"]!.AsObject()[kvp.Key] = kvp.Value!.DeepClone();
							modifiedSyncSettings = true;
						}
					}
					// Check for removed settings
					foreach (var kvp in movieSyncSettings["o"]!.AsObject())
					{
						if (!currentSyncSettings["o"]!.AsObject().ContainsKey(kvp.Key))
						{
							movieSyncSettings["o"]!.AsObject().Remove(kvp.Key);
							modifiedSyncSettings = true;
						}
					}
					syncSettingsToWrite = movieSyncSettings;
				}
				else
				{
					syncSettingsToWrite = currentSyncSettings;
				}
			}
			if (modifiedSyncSettings)
				MessageBox.Show("The available sync settings have changed, and the converted movie's sync settings were updated according to current sync settings.");

			// Now, the temporary .bk2.
			SetStatus("Creating temporary bk2");
			string tempFilePath = Path.GetTempFileName();
			FileWriteResult<ZipStateSaver> bk2result = ZipStateSaver.Create(tempFilePath, 5);
			if (bk2result.IsError)
			{
				MessageBox.Show(bk2result.UserFriendlyErrorMessage());
				return;
			}

			ZipStateSaver bk2Saver = bk2result.Value!;
			CopyLump(BinaryStateLump.Movieheader, bk2Saver, loader);
			CopyLump(BinaryStateLump.MovieSaveRam, bk2Saver, loader);
			CopyLump(BinaryStateLump.UserData, bk2Saver, loader);
			CopyLump(BinaryStateLump.Corestate, bk2Saver, loader);
			CopyLump(BinaryStateLump.CorestateText, bk2Saver, loader);
			if (syncSettingsToWrite != null)
			{
				bk2Saver.PutLump(BinaryStateLump.SyncSettings, (tr) =>
				{
					tr.WriteLine(syncSettingsToWrite.ToJsonString());
				});
			}
			bk2Saver.PutLump(BinaryStateLump.Input, (tr) =>
			{
				tr.WriteLine("[Input]");
				tr.Write("LogKey:");
				tr.WriteLine(Bk2LogEntryGenerator.GenerateLogKey(_emulator.ControllerDefinition));
				tr.WriteLine("[/Input]");
			});
			bk2Saver.CloseAndDispose();
			
			IMovie tempMovie = new Bk2Movie(MovieSession, tempFilePath);
			tempMovie.Load(); // WHY DO WE NEED THIS!?
			MainForm.StartNewMovie(tempMovie, false);
			MainForm.PauseEmulator();
			MovieSession.StopMovie(false);
			File.Delete(tempFilePath);

			FileWriteResult<ZipStateSaver> writeResult = ZipStateSaver.Create(_outputFile, 9);
			if (writeResult.IsError)
			{
				MessageBox.Show(writeResult.UserFriendlyErrorMessage());
				return;
			}
			writer = writeResult.Value!;
			if (syncSettingsToWrite != null)
			{
				writer.PutLump(BinaryStateLump.SyncSettings, (tr) =>
				{
					tr.WriteLine(syncSettingsToWrite.ToJsonString());
				});
			}

			// Copy un-modified things
			SetStatus("Copying data to new file");
			CopyLump(BinaryStateLump.Comments, writer, loader);
			CopyLump(BinaryStateLump.Movieheader, writer, loader);
			CopyLump(BinaryStateLump.Input, writer, loader);
			CopyLump(BinaryStateLump.LagLog, writer, loader);
			CopyLump(BinaryStateLump.Markers, writer, loader);
			CopyLump(BinaryStateLump.MovieSaveRam, writer, loader);
			CopyLump(BinaryStateLump.Session, writer, loader);
			CopyLump(BinaryStateLump.Subtitles, writer, loader);
			CopyLump(BinaryStateLump.Corestate, writer, loader);
			CopyLump(BinaryStateLump.CorestateText, writer, loader);
			CopyLump(BinaryStateLump.UserData, writer, loader);
			bool hasVerificationLog = loader.GetLump(BinaryStateLump.VerificationLog, false, (TextReader _) => { });
			if (hasVerificationLog)
			{
				MessageBox.Show("Your movie has a verification log. This converter will not re-verify it.");
				CopyLump(BinaryStateLump.VerificationLog, writer, loader);
			}
			loader.GetLump(BinaryStateLump.StateHistorySettings, false, (tr) => 
			{
				string json = tr.ReadLine();
				JsonObject jdoc = JsonNode.Parse(json)!.AsObject();
				if (!jdoc.ContainsKey("$type") && jdoc.ContainsKey("CurrentBufferSize"))
				{
					int size1 = (int)jdoc["CurrentBufferSize"]!;
					int size2 = (int)jdoc["RecentBufferSize"]!;
					int size3 = (int)jdoc["GapsBufferSize"]!;
					jdoc = new();
					jdoc["$type"] = "BizHawk.Client.Common.PagedStateManager+PagedSettings, BizHawk.Client.Common";
					if (size1 != 256 || size2 != 128 || size3 != 64)
					{
						jdoc["TotalMemoryLimitMB"]  = size1 + size2 + size3;
						// everything else left blank, they'll use the defaults
					}
					json = jdoc.ToJsonString();
				}

				writer.PutLump(BinaryStateLump.StateHistorySettings, (s) =>
				{
					s.WriteLine(json);
				});
			});

			// convert client settings
			SetStatus("Converting client settings");
			loader.GetLump(BinaryStateLump.ClientSettings, false, (tr) => 
			{
				// namespace
				string json = tr.ReadLine();
				json = json.Replace("InputRollSettings, EmuHawk", "InputRollSettings, BizHawk.Client.EmuHawk");
				// Now we have to handle columns.
				JsonNode jdoc = JsonNode.Parse(json)!;
				JsonArray colElements = jdoc["o"]!["Columns"]!.AsArray();

				// Add columns for inputs that are new in this version, and remove old ones.
				if (colElements[0]!.GetValueKind() == JsonValueKind.Object)
					HandleColumnChanges(colElements);
				else if (colElements[0]!.GetValueKind() == JsonValueKind.Array)
				{
					foreach (JsonArray rollColElements in colElements.OfType<JsonArray>())
						HandleColumnChanges(rollColElements);
				}
				else
				{
					throw new Exception("Unexpected columns JSON in the input file.");
				}
					
				writer.PutLump(BinaryStateLump.ClientSettings, (s) =>
				{
					s.WriteLine(jdoc.ToJsonString());
				}, true);
			});

			// input log
			SetStatus("Converting input log");
			loader.GetLump(BinaryStateLump.Input, true, (TextReader tr) =>
			{
				List<string> newInputs = convertInputs(tr);
				writer.PutLump(BinaryStateLump.Input, (tr) =>
				{
					tr.WriteLine("[Input]");
					tr.Write("LogKey:");
					tr.WriteLine(Bk2LogEntryGenerator.GenerateLogKey(MovieSession.MovieController.Definition));
					foreach (string inputLine in newInputs)
						tr.WriteLine(inputLine);
					tr.WriteLine("[/Input]");
				});
			});

			// Delete greenzone (it wasn't copied)

			// Branches! Uh-oh.
			// Convert branches
			if (!_inputFile.EndsWith(".tasproj"))
			{
				MessageBox.Show("Is this a tasproj? If so, rename it so the file extension is tasproj.");
				return;
			}
			SetStatus("Converting branches");
			statable = _emulator.ServiceProvider.GetService<IStatable>();
			if (statable == null)
			{
				MessageBox.Show("Failed to convert movie: Current emulator does not support savestates???");
				return;
			}

			nheader = new(BinaryStateLump.BranchHeader);
			ncore = new(BinaryStateLump.BranchCoreData);
			ninput = new(BinaryStateLump.BranchInputLog);
			nframebuffer = new(BinaryStateLump.BranchFrameBuffer);
			ncoreframebuffer = new(BinaryStateLump.BranchCoreFrameBuffer);
			nmarkers = new(BinaryStateLump.BranchMarkers);
			nusertext = new(BinaryStateLump.BranchUserText);

			_doingBranches = !fastConvertBox.Checked;
			_branchInputs = new();
			_statesForBranches = new();

			while (loader.GetLump(nheader, false, (TextReader _) => { }))
			{
				CopyLump(nframebuffer, writer, loader);
				CopyLump(ncoreframebuffer, writer, loader);
				CopyLump(nmarkers, writer, loader);
				CopyLump(nusertext, writer, loader);
				// Convert inputs
				loader.GetLump(ninput, true, (tr) =>
				{
					_branchInputs.Add(convertInputs(tr, true));
					writer.PutLump(ninput, (tr) =>
					{
						foreach (string inputLine in _branchInputs[_branchInputs.Count - 1])
							tr.WriteLine(inputLine);
					});

					if (fastConvertBox.Checked) _branchInputs.Clear(); // don't need to keep this
				});

				if (fastConvertBox.Checked)
				{
					// Update the state
					writer.PutLump(ncore, statable.SaveStateBinary);
					// Update the header's frame number
					loader.GetLump(nheader, true, (tr) =>
					{
						JsonNode header = JsonNode.Parse(tr.ReadToEnd())!;
						header["Frame"] = 0;
						writer.PutLump(nheader, (tr) => tr.WriteLine(header.ToJsonString()));
					});
				}
				else
				{
					CopyLump(nheader, writer, loader);
					// GET THE STATE
					int frame = 0;
					loader.GetLump(nheader, true, (tr) =>
					{
						JsonNode header = JsonNode.Parse(tr.ReadToEnd())!;
						frame = (int)header["Frame"]!;
					});
					int currentBranchId = _branchInputs.Count - 1;
					if (currentBranchId != 0)
					{
						int latestFrame = 0;
						int latestBranch = 0;
						for (int i = 0; i < currentBranchId; i++)
						{
							List<string> inputs = _branchInputs[i];
							int divergeAt = DivergentPoint(_branchInputs[currentBranchId], inputs, Math.Min(_statesForBranches[i].endFrame, frame) - 1);
							if (divergeAt > latestFrame)
							{
								latestFrame = divergeAt;
								latestBranch = i;
							}
						}
						_statesForBranches[latestBranch].statesToMake.Add(new() { frame = latestFrame, branch = currentBranchId });
					}
					_statesForBranches.Add(new() {
						stateToLoad = null,
						statesToMake = new(),
						endFrame = frame,
					});
				}

				nheader.Increment();
				ncore.Increment();
				ninput.Increment();
				nframebuffer.Increment();
				ncoreframebuffer.Increment();
				nmarkers.Increment();
				nusertext.Increment();
			}

			if (!fastConvertBox.Checked)
			{
				ncore = new(BinaryStateLump.BranchCoreData);
				bnum = 0;
				SetStatus($"Updating branch {bnum}");
				statable = _emulator.AsStatable();

				UpdateAfter();
				MainForm.UnpauseEmulator();
			}
			else
			{
				writer.CloseAndDispose();
				SetStatus("Done");
			}

			loader.Dispose();
		}

		private bool _doingBranches = false;
		IStatable statable = null!;

		protected override void UpdateAfter()
		{
			base.UpdateAfter();
			if (!_doingBranches)
				return;

			foreach (var x in _statesForBranches[bnum].statesToMake.Where(t => t.frame == _emulator.Frame))
			{
				_statesForBranches[x.branch].stateToLoad = statable.CloneSavestate();
			}

			if (_emulator.Frame == _statesForBranches[bnum].endFrame)
			{
				writer!.PutLump(ncore, statable.SaveStateBinary);
				ncore.Increment();

				bnum++;
				SetStatus($"Updating branch {bnum}");
				if (bnum == _branchInputs.Count)
				{
					_doingBranches = false;
					SetStatus("Done!");
					MainForm.PauseEmulator();
					writer.CloseAndDispose();
					writer = null;
					return;
				}
				statable.LoadStateBinary(_statesForBranches[bnum].stateToLoad!);
			}

			List<string> inputs = _branchInputs[bnum];
			if (_emulator.Frame < inputs.Count)
				_inputApi.SetFromMnemonicStr(inputs[_emulator.Frame]);
		}

		protected override void FastUpdateAfter() => UpdateAfter();
	}
}
