using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Agent;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The debugger's output and call stack, trimmed for the model.</summary>
    public class DebuggerTextTests
    {
        [Theory]
        [InlineData("this->m_mergeDynDll->m_fnCreateMpmMerge(pMd5Checker)", "m_fnCreateMpmMerge")]
        [InlineData("this->m_pIMpmMerge->mergeVector(maps, path, date)", "mergeVector")]
        [InlineData("order.Save()", "Save")]
        [InlineData("this->m_pIMpmMerge->getErrorMessage(0)", null)]
        [InlineData("items.size()", null)]
        [InlineData("name.c_str()", null)]
        [InlineData("(Airbus::IMpmMerge*)0x0000025cde0cc320", null)]
        [InlineData("sizeof(Order) + static_cast<int>(x)", null)]
        [InlineData("list.Count(x => x.IsValid())", null)]
        [InlineData("text == \"Save(1)\"", null)]
        [InlineData("customer.IsVip()", null)]
        public void A_call_that_may_change_the_program_is_found(string expression, string expected)
        {
            Assert.Equal(expected, DebuggerText.ChangingCall(expression));
        }

        [Fact]
        public void A_program_that_mixes_debug_and_release_runtimes_is_told()
        {
            var output = "'MPM.UnitTests.exe' (Win32): Loaded 'C:\\src\\buildDebug\\MPM.UnitTests.exe'. Symbols loaded.\n" +
                         "'MPM.UnitTests.exe' (Win32): Loaded 'C:\\Windows\\System32\\msvcp140d.dll'.\n" +
                         "'MPM.UnitTests.exe' (Win32): Loaded 'C:\\src\\MPM_Gdal\\buildReleaseInst\\bin\\MpmMergeDll.dll'. Module was built without symbols.\n" +
                         "'MPM.UnitTests.exe' (Win32): Loaded 'C:\\Windows\\System32\\msvcp140.dll'.\n";

            var note = DebuggerText.MixedRuntimes(output);
            Assert.Contains("debug and the release C++ runtime", note);
            Assert.Contains(@"buildReleaseInst\bin\MpmMergeDll.dll", note);
            Assert.Null(DebuggerText.MixedRuntimes(output.Replace("msvcp140.dll", "kernel32.dll")));   // only the debug one
        }

        [Theory]
        [InlineData("0xcccccccccccccccc", "not been given a value yet")]
        [InlineData("0xcccccccc", "not been given a value yet")]
        [InlineData("-858993460", "not been given a value yet")]
        [InlineData("-9.2559631349317831e+61", "not been given a value yet")]
        [InlineData("-107374176", "not been given a value yet")]
        [InlineData("0xcdcdcdcdcdcdcdcd", "never set")]
        [InlineData("0xdddddddddddddddd", "freed")]
        [InlineData("0xfeeefeeefeeefeee", "freed")]
        [InlineData("0x0000025cde0cc320", null)]
        [InlineData("0xcc", null)]
        [InlineData("42", null)]
        public void The_fill_values_of_the_debug_runtime_are_explained(string value, string expected)
        {
            var note = DebuggerText.FillNote(value);
            if (expected == null) Assert.Null(note);
            else Assert.Contains(expected, note);
        }

        [Fact]
        public void Module_loads_and_thread_exits_are_left_out_of_the_debug_output()
        {
            var lines = new[]
            {
                "'calc_tests.exe' (Win32): Loaded 'C:\\Windows\\System32\\ntdll.dll'. Symbol loading disabled by Include/Exclude setting.",
                "'testhost.exe' (CoreCLR: clrhost): Loaded 'C:\\x\\Shop.dll'. Symbols loaded.",
                "The thread 36716 has exited with code 0 (0x0).",
                "C:\\src\\tests\\pricing_test.cpp(11): error: Expected equality of these values:",
                "The program '[36980] calc_tests.exe' has exited with code 1 (0x1).",
            };

            var kept = DebuggerText.WithoutNoise(lines).ToList();

            Assert.Equal(new[] { lines[3], lines[4] }, kept);
        }

        [Fact]
        public void Long_runs_of_frames_of_one_file_are_collapsed_and_keep_their_index()
        {
            var stack = new JArray(
                Frame(0, "calc::BulkDiscountPercent", @"C:\src\calc\pricing.cpp"),
                Frame(1, "BulkDiscount_TenUnits_Test::TestBody", @"C:\src\tests\pricing_test.cpp"));
            for (var i = 2; i < 12; i++) stack.Add(Frame(i, "testing::internal::Run" + i, @"C:\b\_deps\googletest-src\googletest\src\gtest.cc"));
            stack.Add(Frame(12, "main", @"C:\b\_deps\googletest-src\googletest\src\gtest_main.cc"));

            var collapsed = DebuggerText.CollapseRuns(stack);

            Assert.Equal(6, collapsed.Count);
            Assert.Equal(3, (int)collapsed[3]["index"]);
            Assert.Equal("… 8 more frames in gtest.cc", (string)collapsed[4]["function"]);
            Assert.Equal(12, (int)collapsed[5]["index"]);
        }

        [Fact]
        public void Short_runs_and_frames_without_a_file_stay()
        {
            var stack = new JArray(Frame(0, "a", @"C:\x.cpp"), Frame(1, "b", @"C:\x.cpp"), Frame(2, "c", @"C:\x.cpp"),
                new JObject { ["index"] = 3, ["function"] = "[External Code]" }, new JObject { ["index"] = 4, ["function"] = "[External Code]" });

            Assert.Equal(5, DebuggerText.CollapseRuns(stack).Count);
        }

        [Fact]
        public void Long_runs_of_frames_without_source_are_collapsed()
        {
            var stack = new JArray(Frame(0, "main", @"C:\x.cpp"));
            for (var i = 1; i < 6; i++) stack.Add(new JObject { ["index"] = i, ["function"] = "00007ffa4fdddda" + i });

            var collapsed = DebuggerText.CollapseRuns(stack);

            Assert.Equal(4, collapsed.Count);
            Assert.Equal("… 3 more frames without source", (string)collapsed[3]["function"]);
        }

        [Theory]
        [InlineData("x = 5", true)]
        [InlineData("order.Total += 1", true)]
        [InlineData("i++", true)]
        [InlineData("--count", true)]
        [InlineData("flags <<= 2", true)]
        [InlineData("name ??= \"a\"", true)]
        [InlineData("x == 5", false)]
        [InlineData("a <= b && c >= d && e != f", false)]
        [InlineData("items.Where(i => i.Price > 3).Count()", false)]
        [InlineData("text.Contains(\"a=b\")", false)]
        [InlineData("order.Subtotal * 0.10m", false)]
        [InlineData("-x", false)]
        public void Evaluating_reads_values_and_an_assignment_is_told_apart(string expression, bool assignment) =>
            Assert.Equal(assignment, DebuggerText.IsAssignment(expression));

        [Theory]
        [InlineData("too few arguments in function call", "default arguments")]
        [InlineData("Implicit constructor call not supported.", "convert the arguments")]
        [InlineData("no suitable constructor exists to convert from \"const char [6]\" to \"key_type\"", "convert the arguments")]
        [InlineData("Function evaluation is disabled because a previous function evaluation timed out.", "cannot call this function")]
        public void A_call_the_debugger_cannot_evaluate_says_to_read_the_members_instead(string error, string says)
        {
            var hint = DebuggerText.HintFor(error);
            Assert.Contains(says, hint);
            Assert.Contains("members", hint);
        }

        [Fact]
        public void A_call_optimized_away_also_says_to_read_the_members() =>
            Assert.Contains("members", DebuggerText.HintFor("Function std::vector<calc::Line>::at has no address, possibly due to compiler optimizations."));

        [Fact]
        public void A_string_expanded_into_its_characters_reads_as_its_text()
        {
            var members = new List<(string, string, string)>
            {
                ("[size]", "unsigned __int64", "4"), ("[capacity]", "unsigned __int64", "15"), ("[allocator]", "std::_Compressed_pair<…>", "{...}"),
                ("[0]", "char", "'P'"), ("[1]", "char", "80 'E'"), ("[2]", "char", "'\\''"), ("[3]", "char", "'\\n'"),
            };
            Assert.Equal("PE'\n", DebuggerText.TextOf(members, "std::string"));
            Assert.Equal("", DebuggerText.TextOf(new List<(string, string, string)> { ("[size]", "unsigned __int64", "0") }, "std::basic_string<char>"));
        }

        [Fact]
        public void Characters_written_in_hexadecimal_are_read_too()
        {
            // The bytes of a union read as a string: '\x2' made Regex.Unescape throw and the whole evaluation failed.
            var members = new List<(string, string, string)> { ("[0]", "char", "'a'"), ("[1]", "char", "'\\x2'"), ("[2]", "char", "'\\q'") };
            Assert.Equal("a\u0002\\q", DebuggerText.TextOf(members, "std::string"));
        }

        [Fact]
        public void Long_template_types_are_shortened()
        {
            const string json = "nlohmann::json_abi_v3_11_3::basic_json<std::map,std::vector,std::string,bool,__int64,unsigned __int64,double,std::allocator,nlohmann::json_abi_v3_11_3::adl_serializer,std::vector<unsigned char,std::allocator<unsigned char>>,void>";
            var map = "std::map<std::string," + json + ",std::less<void>,std::allocator<std::pair<std::string const ," + json + ">>> * const";

            Assert.Equal("nlohmann::basic_json<std::map,std::vector,…>", DebuggerText.ShortType(json));
            Assert.Equal("std::map<std::string,nlohmann::basic_json<…>,…> * const", DebuggerText.ShortType(map));
            Assert.Equal("int", DebuggerText.ShortType("int"));
            Assert.Equal("std::vector<int,std::allocator<int>>", DebuggerText.ShortType("std::vector<int,std::allocator<int>>"));
        }

        [Theory]
        [InlineData("object", true)]
        [InlineData("array", true)]
        [InlineData("true", false)]
        [InlineData("42", false)]
        [InlineData("\"text\"", false)]
        [InlineData("{...}", false)]
        [InlineData("0x000002309ae14cc0", false)]
        public void The_tag_of_a_tagged_union_is_an_enum_name(string value, bool tag) =>
            Assert.Equal(tag, DebuggerText.LooksLikeTag(value));

        [Fact]
        public void Other_containers_are_not_read_as_text()
        {
            var ints = new List<(string, string, string)> { ("[size]", "unsigned __int64", "2"), ("[0]", "int", "5"), ("[1]", "int", "7") };
            Assert.Null(DebuggerText.TextOf(ints, "std::vector<int>"));
            Assert.Null(DebuggerText.TextOf(new List<(string, string, string)> { ("quantity", "int", "10") }, "calc::Line"));
        }

        [Fact]
        public void An_expression_the_debugger_cannot_evaluate_is_tried_by_its_parts()
        {
            Assert.Equal(new[] { "metaData.at(\"bands\").at(0).at(\"metadata\")", "metaData.at(\"bands\").at(0)", "metaData.at(\"bands\")", "metaData" },
                DebuggerText.Prefixes("metaData.at(\"bands\").at(0).at(\"metadata\").is_object()"));
            Assert.Equal(new[] { "order->lines[2]", "order->lines", "order" }, DebuggerText.Prefixes("order->lines[2].sku"));
            Assert.Equal(new[] { "metaData" }, DebuggerText.Prefixes("metaData.dump(4)"));
            Assert.Empty(DebuggerText.Prefixes("total"));
        }

        [Fact]
        public void A_cast_the_debugger_cannot_do_falls_back_to_the_variable_it_names()
        {
            var frame = new[] { "animal", "big", "Dog" };
            Assert.Equal(new[] { "animal" }, DebuggerText.Candidates("dynamic_cast<Dog2*>(animal.get())", frame).Skip(DebuggerText.Prefixes("dynamic_cast<Dog2*>(animal.get())").Count()));
            Assert.Equal(new[] { "order->lines[2]", "order->lines", "order" }, DebuggerText.Candidates("order->lines[2].sku", new[] { "order", "sku" }));
            Assert.DoesNotContain("animal", DebuggerText.Candidates("\"animal\".size()", frame));
        }

        [Fact]
        public void An_unknown_name_has_no_hint_of_its_own() =>
            Assert.Null(DebuggerText.HintFor("identifier \"metaDta\" is undefined"));

        [Theory]
        [InlineData("const char *", "const char")]
        [InlineData("char*", "char")]
        [InlineData("const wchar_t *", "const wchar_t")]
        [InlineData("unsigned char *", "unsigned char")]
        [InlineData("char const * const", "char const")]
        [InlineData("char16_t *", "char16_t")]
        [InlineData("int *", null)]
        [InlineData("char * *", null)]
        [InlineData("std::string", null)]
        public void A_char_pointer_is_read_as_the_text_behind_it(string type, string element) =>
            Assert.Equal(element, DebuggerText.CharPointerElement(type));

        [Theory]
        [InlineData("char[16]", true)]
        [InlineData("wchar_t[8]", true)]
        [InlineData("unsigned char[6]", true)]
        [InlineData("float[5]", false)]
        [InlineData("char *", false)]
        public void Arrays_of_characters_are_text(string type, bool text) =>
            Assert.Equal(text, DebuggerText.IsCharArray(type));

        [Fact]
        public void The_text_behind_a_char_pointer_is_an_array_without_quotes()
        {
            Assert.Equal("*(const char(*)[256])(cstring)", DebuggerText.TextBehind("cstring", "const char"));
            Assert.Equal("hello world", DebuggerText.Unquote("\"hello world\""));
            Assert.Equal("label", DebuggerText.Unquote("L\"label\""));
            Assert.Null(DebuggerText.Unquote("0x00007ff6129f27d8"));
            Assert.Equal("a\nb\u0002", DebuggerText.UnescapeText("a\\nb\\x2"));
        }

        [Theory]
        [InlineData("float *", true)]
        [InlineData("`anonymous-namespace'::Node *", true)]
        [InlineData("void *", false)]
        [InlineData("const char *", false)]
        [InlineData("int (__cdecl*)(int)", false)]
        [InlineData("double", false)]
        public void Only_pointers_to_data_can_be_arrays(string type, bool data) =>
            Assert.Equal(data, DebuggerText.IsDataPointer(type));

        [Fact]
        public void The_vtable_and_void_pointers_are_not_arrays()
        {
            Assert.False(DebuggerText.IsDataPointer("void * *", "__vfptr"));
            Assert.True(DebuggerText.IsUntyped("void *"));
            Assert.True(DebuggerText.IsUntyped("const void *"));
            Assert.False(DebuggerText.IsUntyped("void * *"));
        }

        [Theory]
        [InlineData("count", true)]
        [InlineData("size", true)]
        [InlineData("m_size", true)]
        [InlineData("length", true)]
        [InlineData("n", true)]
        [InlineData("numItems", true)]
        [InlineData("number", false)]
        [InlineData("nItems", true)]
        [InlineData("itemCount", true)]
        [InlineData("bufferLen", true)]
        [InlineData("value", false)]
        [InlineData("next", false)]
        public void A_member_that_counts_is_known_by_its_name(string name, bool counts) =>
            Assert.Equal(counts, DebuggerText.IsCountName(name));

        [Theory]
        [InlineData("unsigned __int64", "5", 5L)]
        [InlineData("int", "0x0000000a", 10L)]
        [InlineData("size_t", "12", 12L)]
        [InlineData("double", "5.0000", null)]
        [InlineData("int *", "0x00001", null)]
        public void The_number_a_counting_member_holds(string type, string value, long? count) =>
            Assert.Equal(count, DebuggerText.Count(type, value));

        [Fact]
        public void A_member_is_an_expression_when_its_name_is_one()
        {
            Assert.Equal("(samples).data", DebuggerText.Member("samples", "Samples", "data"));
            Assert.Equal("(first)->next", DebuggerText.Member("first", "Node *", "next"));
            Assert.Equal("(points)[1]", DebuggerText.Member("points", "std::vector<Point>", "[1]"));
            Assert.Null(DebuggerText.Member("shared", "std::shared_ptr<Point>", "[ptr]"));
            Assert.Null(DebuggerText.Member("counts", "std::map<std::string,int>", "[\"apples\"]"));
            Assert.Null(DebuggerText.Member(null, "Samples", "data"));
        }

        [Theory]
        [InlineData(".?AUDog@?A0x4244ae35@@", "`anonymous-namespace'::Dog")]
        [InlineData(".?AVDog@animals@@", "animals::Dog")]
        [InlineData(".?AVShape@@", "Shape")]
        [InlineData(".?AV?$vector@HV?$allocator@H@std@@@std@@", null)]
        [InlineData("Dog", null)]
        public void The_real_class_comes_from_its_rtti_name(string decorated, string name) =>
            Assert.Equal(name, DebuggerText.ClassFromRtti(decorated));

        [Fact]
        public void Addresses_and_classes_of_pointer_values()
        {
            Assert.Equal("0x0000027b0aa82aa0", DebuggerText.Address("0x0000027b0aa82aa0 {name=\"Rex\"}"));
            Assert.Null(DebuggerText.Address("0x0000000000000000"));
            Assert.Null(DebuggerText.Address("{...}"));
            Assert.Equal("`anonymous-namespace'::Animal", DebuggerText.ClassOf("`anonymous-namespace'::Animal *"));
            Assert.Equal("`anonymous-namespace'::Animal", DebuggerText.ClassOf("const `anonymous namespace'::Animal"));
        }

        private static JObject Frame(int index, string function, string file) =>
            new JObject { ["index"] = index, ["function"] = function, ["file"] = file, ["line"] = 1 };
    }
}
