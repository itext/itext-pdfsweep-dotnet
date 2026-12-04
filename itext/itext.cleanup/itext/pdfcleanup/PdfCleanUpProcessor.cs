/*
This file is part of the iText (R) project.
Copyright (c) 1998-2026 Apryse Group NV
Authors: Apryse Software.

This program is offered under a commercial and under the AGPL license.
For commercial licensing, contact us at https://itextpdf.com/sales.  For AGPL licensing, see below.

AGPL licensing:
This program is free software: you can redistribute it and/or modify
it under the terms of the GNU Affero General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU Affero General Public License for more details.

You should have received a copy of the GNU Affero General Public License
along with this program.  If not, see <https://www.gnu.org/licenses/>.
*/
using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using iText.Commons;
using iText.Commons.Datastructures;
using iText.Commons.Internal.Runtime;
using iText.Commons.Utils;
using iText.IO.Image;
using iText.IO.Source;
using iText.Kernel.Colors;
using iText.Kernel.Exceptions;
using iText.Kernel.Font;
using iText.Kernel.Geom;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Annot;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Data;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using iText.Kernel.Pdf.Colorspace.Shading;
using iText.Kernel.Pdf.Tagging;
using iText.Kernel.Pdf.Tagutils;
using iText.Kernel.Pdf.Xobject;
using iText.PdfCleanup.Logs;
using iText.PdfCleanup.Util;

namespace iText.PdfCleanup {
    /// <summary>PDF content stream processor, which filters content to be cleaned up.</summary>
    public class PdfCleanUpProcessor : PdfCanvasProcessor {
        private static readonly ICollection<String> TEXT_SHOWING_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new 
            HashSet<String>(JavaUtil.ArraysAsList("TJ", "Tj", "'", "\"")));

        private static readonly ICollection<String> PATH_CONSTRUCTION_OPERATORS = JavaCollectionsUtil.UnmodifiableSet
            (new HashSet<String>(JavaUtil.ArraysAsList("m", "l", "c", "v", "y", "h", "re")));

        private static readonly ICollection<String> STROKE_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new HashSet
            <String>(JavaUtil.ArraysAsList("S", "s", "B", "B*", "b", "b*")));

        private static readonly ICollection<String> NW_FILL_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new HashSet
            <String>(JavaUtil.ArraysAsList("f", "F", "B", "b")));

        private static readonly ICollection<String> EO_FILL_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new HashSet
            <String>(JavaUtil.ArraysAsList("f*", "B*", "b*")));

        private static readonly ICollection<String> PATH_PAINTING_OPERATORS;

        private static readonly ICollection<String> CLIPPING_PATH_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(
            new HashSet<String>(JavaUtil.ArraysAsList("W", "W*")));

        private static readonly ICollection<String> LINE_STYLE_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new 
            HashSet<String>(JavaUtil.ArraysAsList("w", "J", "j", "M", "d")));

        private static readonly ICollection<String> STROKE_COLOR_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new 
            HashSet<String>(JavaUtil.ArraysAsList("CS", "SC", "SCN", "G", "RG", "K")));

        private static readonly ICollection<String> FILL_COLOR_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(new 
            HashSet<String>(JavaUtil.ArraysAsList("cs", "sc", "scn", "g", "rg", "k")));

        // TL actually is not a text positioning operator, but we need to process it with them
        private static readonly ICollection<String> TEXT_POSITIONING_OPERATORS = JavaCollectionsUtil.UnmodifiableSet
            (new HashSet<String>(JavaUtil.ArraysAsList("Td", "TD", "Tm", "T*", "TL")));

        // Redacted ActualText and Alt entries of the canvas tags that are associated with the redacted content
        // will be replaced with this value
        private const String REDACTED_CONTENT = "Redacted content";

        // these operators are processed via PdfCanvasProcessor graphics state and event listener
        private static readonly ICollection<String> IGNORED_OPERATORS;

        static PdfCleanUpProcessor() {
            // HashSet is required in order to autoport correctly in .Net
            HashSet<String> tempSet = new HashSet<String>();
            tempSet.AddAll(STROKE_OPERATORS);
            tempSet.AddAll(NW_FILL_OPERATORS);
            tempSet.AddAll(EO_FILL_OPERATORS);
            tempSet.Add("n");
            PATH_PAINTING_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(tempSet);
            tempSet = new HashSet<String>();
            tempSet.AddAll(PATH_CONSTRUCTION_OPERATORS);
            tempSet.AddAll(CLIPPING_PATH_OPERATORS);
            tempSet.AddAll(LINE_STYLE_OPERATORS);
            tempSet.AddAll(JavaUtil.ArraysAsList("Tc", "Tw", "Tz", "Tf", "Tr", "Ts"));
            tempSet.AddAll(JavaUtil.ArraysAsList("BMC", "BDC"));
            IGNORED_OPERATORS = JavaCollectionsUtil.UnmodifiableSet(tempSet);
        }

        private PdfDocument document;

        private PdfPage currentPage;

        private PdfCleanUpFilter filter;

        private Stack<PdfCanvas> canvasStack;

        private bool removeAnnotIfPartOverlap = true;

        /// <summary>
        /// In
        /// <c>notAppliedGsParams</c>
        /// field not written graphics state params are stored.
        /// </summary>
        /// <remarks>
        /// In
        /// <c>notAppliedGsParams</c>
        /// field not written graphics state params are stored.
        /// Stack represents gs params on different levels of the q/Q nesting (see
        /// <see cref="NotAppliedGsParams"/>
        /// ).
        /// On "q" operator new
        /// <c>NotAppliedGsParams</c>
        /// is pushed to the stack and on "Q" it is popped.
        /// <para />
        /// When operators are applied, they are written from the outer to inner nesting level, separated by "q".
        /// After being written the stack is cleared.
        /// <para />
        /// Graphics state parameters are applied in two ways:
        /// <list type="bullet">
        /// <item><description>
        /// first - right before writing text content, text state in current gs is compare to the text state of the text
        /// render info gs and difference is applied to current gs;
        /// </description></item>
        /// <item><description>
        /// second - through list of the not applied gs params. Right before writing some content, this list is checked,
        /// and if something affecting content is stored in this list it will be applied.
        /// </description></item>
        /// </list>
        /// </remarks>
        private LinkedList<PdfCleanUpProcessor.NotAppliedGsParams> notAppliedGsParams;

        private LinkedList<CanvasTag> notWrittenTags;

        // Stack of form XObject streams currently being processed.
        // Used to match MCRs by their /Stm entry when content is inside a form XObject.
        private Stack<PdfStream> currentFormXObjectStack;

        private int numOfOpenedTagsInsideText;

        private bool btEncountered;

        private bool isInText;

        private TextPositioning textPositioning;

        private FilteredImagesCache filteredImagesCache;

//\cond DO_NOT_DOCUMENT
        internal PdfCleanUpProcessor(IList<Rectangle> cleanUpRegions, PdfDocument document)
            : this(cleanUpRegions, document, new CleanUpProperties()) {
        }
//\endcond

//\cond DO_NOT_DOCUMENT
        internal PdfCleanUpProcessor(IList<Rectangle> cleanUpRegions, PdfDocument document, CleanUpProperties properties
            )
            : base(new PdfCleanUpEventListener()) {
            this.document = document;
            this.filter = new PdfCleanUpFilter(cleanUpRegions, properties);
            this.canvasStack = new Stack<PdfCanvas>();
            this.notAppliedGsParams = new LinkedList<PdfCleanUpProcessor.NotAppliedGsParams>();
            this.notAppliedGsParams.AddFirst(new PdfCleanUpProcessor.NotAppliedGsParams());
            this.notWrittenTags = new LinkedList<CanvasTag>();
            this.currentFormXObjectStack = new Stack<PdfStream>();
            this.numOfOpenedTagsInsideText = 0;
            this.btEncountered = false;
            this.isInText = false;
            this.textPositioning = new TextPositioning();
        }
//\endcond

        public override void ProcessPageContent(PdfPage page) {
            currentPage = page;
            base.ProcessPageContent(page);
        }

        /// <summary>Process the annotations of a page.</summary>
        /// <remarks>
        /// Process the annotations of a page.
        /// Default process behaviour is to remove the annotation if there is (partial) overlap with a redaction region
        /// </remarks>
        /// <param name="page">the page to process</param>
        /// <param name="regions">a list of redaction regions</param>
        /// <param name="redactRedactAnnotations">true if annotation with subtype /Redact should also be removed</param>
        public virtual void ProcessPageAnnotations(PdfPage page, IList<Rectangle> regions, bool redactRedactAnnotations
            ) {
            // Iterate over annotations
            foreach (PdfAnnotation annot in page.GetAnnotations()) {
                PdfName annotSubtype = annot.GetSubtype();
                if (PdfName.Popup.Equals(annotSubtype)) {
                    // we handle popup annots together with PdfMarkupAnnotation annots only
                    continue;
                }
                if (!redactRedactAnnotations && PdfName.Redact.Equals(annotSubtype)) {
                    continue;
                }
                // Check against regions
                foreach (Rectangle region in regions) {
                    if (AnnotationIsToBeRedacted(annot, region)) {
                        if (annot is PdfMarkupAnnotation) {
                            PdfPopupAnnotation popup = ((PdfMarkupAnnotation)annot).GetPopup();
                            if (popup != null) {
                                page.RemoveAnnotation(popup);
                            }
                        }
                        page.RemoveAnnotation(annot);
                        break;
                    }
                }
            }
        }

//\cond DO_NOT_DOCUMENT
        internal virtual void SetFilteredImagesCache(FilteredImagesCache cache) {
            this.filteredImagesCache = cache;
        }
//\endcond

        /// <param name="contentBytes">the bytes of a content stream</param>
        /// <param name="resources">the resources of the content stream. Must not be null.</param>
        public override void ProcessContent(byte[] contentBytes, PdfResources resources) {
            canvasStack.Push(new PdfCanvas(new PdfStream(), new PdfResources(), document));
            if (canvasStack.Count == 1) {
                // If it is the first canvas, we begin to wrap it with q
                GetCanvas().SaveState();
            }
            base.ProcessContent(contentBytes, resources);
        }

        // Here we don't pop() canvases by intent. It is the responsibility of the one who utilizes the canvas data
        public override IEventListener GetEventListener() {
            return eventListener;
        }

//\cond DO_NOT_DOCUMENT
        internal virtual PdfCanvas PopCleanedCanvas() {
            // If it is the last canvas, we finish to wrap it with Q
            if (canvasStack.Count == 1) {
                GetCanvas().RestoreState();
            }
            return canvasStack.Pop();
        }
//\endcond

        protected override void InvokeOperator(PdfLiteral @operator, IList<PdfObject> operands) {
            String operatorString = @operator.ToString();
            WriteGsParamsIfFormXObject(operatorString, operands);
            base.InvokeOperator(@operator, operands);
            PopCanvasIfFormXObject(operatorString, operands);
            FilterContent(operatorString, operands);
        }

        protected override void BeginMarkedContent(PdfName tag, PdfDictionary dict) {
            base.BeginMarkedContent(tag, dict);
            // We might need to redact ActualText and Alt entries of the tags that are associated with the content.
            // So we make them indirect.
            EnsureIndirectIfCanBeRedacted(dict);
            notWrittenTags.AddFirst(new CanvasTag(tag).SetProperties(dict));
            if (btEncountered) {
                ++numOfOpenedTagsInsideText;
            }
        }

//\cond DO_NOT_DOCUMENT
        internal static void WriteOperands(PdfCanvas canvas, IList<PdfObject> operands) {
            int index = 0;
            foreach (PdfObject obj in operands) {
                canvas.GetContentStream().GetOutputStream().Write(obj);
                if (operands.Count > ++index) {
                    canvas.GetContentStream().GetOutputStream().WriteSpace();
                }
                else {
                    canvas.GetContentStream().GetOutputStream().WriteNewLine();
                }
            }
        }
//\endcond

//\cond DO_NOT_DOCUMENT
        internal static Matrix OperandsToMatrix(IList<PdfObject> operands) {
            float a = ((PdfNumber)operands[0]).FloatValue();
            float b = ((PdfNumber)operands[1]).FloatValue();
            float c = ((PdfNumber)operands[2]).FloatValue();
            float d = ((PdfNumber)operands[3]).FloatValue();
            float e = ((PdfNumber)operands[4]).FloatValue();
            float f = ((PdfNumber)operands[5]).FloatValue();
            return new Matrix(a, b, c, d, e, f);
        }
//\endcond

        protected override void EventOccurred(IEventData data, EventType type) {
            if (supportedEvents == null || supportedEvents.Contains(type)) {
                eventListener.EventOccurred(data, type);
            }
        }

//\cond DO_NOT_DOCUMENT
        /// <summary>Returns the last canvas without removing it.</summary>
        /// <returns>the last canvas in canvasStack.</returns>
        internal virtual PdfCanvas GetCanvas() {
            return canvasStack.Peek();
        }
//\endcond

//\cond DO_NOT_DOCUMENT
        /// <summary>Adds tag to the deque of not written tags.</summary>
        /// <param name="tag">tag to be added.</param>
        internal virtual void AddNotWrittenTag(CanvasTag tag) {
            notWrittenTags.AddFirst(tag);
        }
//\endcond

//\cond DO_NOT_DOCUMENT
        /// <summary>Opens all tags from deque of not written tags.</summary>
        /// <remarks>Opens all tags from deque of not written tags. Should be called before some content is drawn.</remarks>
        internal virtual void OpenNotWrittenTags() {
            CanvasTag tag = notWrittenTags.PollLast();
            while (tag != null) {
                GetCanvas().OpenTag(tag);
                tag = notWrittenTags.PollLast();
            }
        }
//\endcond

        private void EnsureIndirectIfCanBeRedacted(PdfDictionary props) {
            if (props != null && (props.ContainsKey(PdfName.ActualText) || props.ContainsKey(PdfName.Alt)) && !props.IsIndirect
                ()) {
                props.MakeIndirect(document);
            }
        }

        private bool AnnotationIsToBeRedacted(PdfAnnotation annotation, Rectangle redactRegion) {
            // TODO(DEVSIX-1605,DEVSIX-1606,DEVSIX-1607,DEVSIX-1608,DEVSIX-1609)
            removeAnnotIfPartOverlap = true;
            PdfName annotationType = annotation.GetPdfObject().GetAsName(PdfName.Subtype);
            if (annotationType.Equals(PdfName.Watermark)) {
                // TODO /FixedPrint entry effect is not fully investigated: DEVSIX-2471
                ILogger logger = ITextLogManager.GetLogger(typeof(iText.PdfCleanup.PdfCleanUpProcessor));
                logger.LogWarning(CleanUpLogMessageConstant.REDACTION_OF_ANNOTATION_TYPE_WATERMARK_IS_NOT_SUPPORTED);
            }
            PdfArray rectAsArray = annotation.GetRectangle();
            Rectangle rect = null;
            if (rectAsArray != null) {
                rect = rectAsArray.ToRectangle();
            }
            bool annotationIsToBeRedacted = ProcessAnnotationRectangle(redactRegion, rect);
            // Special processing for some types of annotations.
            if (PdfName.Link.Equals(annotationType)) {
                PdfArray quadPoints = ((PdfLinkAnnotation)annotation).GetQuadPoints();
                if (QuadPointsForLinkAnnotationAreValid(rect, quadPoints)) {
                    annotationIsToBeRedacted = ProcessAnnotationQuadPoints(redactRegion, quadPoints);
                }
            }
            else {
                if (annotationType.Equals(PdfName.Highlight) || annotationType.Equals(PdfName.Underline) || annotationType
                    .Equals(PdfName.Squiggly) || annotationType.Equals(PdfName.StrikeOut)) {
                    PdfArray quadPoints = ((PdfTextMarkupAnnotation)annotation).GetQuadPoints();
                    // The annotation dictionary’s AP entry, if present, shall take precedence over QuadPoints.
                    if (quadPoints != null && annotation.GetAppearanceDictionary() == null) {
                        try {
                            annotationIsToBeRedacted = ProcessAnnotationQuadPoints(redactRegion, quadPoints);
                        }
                        catch (PdfException) {
                        }
                    }
                }
                else {
                    // if quad points array cannot be processed, simply ignore it
                    if (annotationType.Equals(PdfName.Line)) {
                        PdfArray line = ((PdfLineAnnotation)annotation).GetLine();
                        if (line != null) {
                            Rectangle drawnLineRectangle = line.ToRectangle();
                            // Line annotation might contain line leaders, so let's double check overlapping with /Rect area, for simplicity.
                            // TODO DEVSIX-1607
                            annotationIsToBeRedacted = annotationIsToBeRedacted || ProcessAnnotationRectangle(redactRegion, drawnLineRectangle
                                );
                        }
                    }
                }
            }
            return annotationIsToBeRedacted;
        }

        private bool ProcessAnnotationQuadPoints(Rectangle redactRegion, PdfArray quadPoints) {
            IList<Rectangle> boundingRectangles = Rectangle.CreateBoundingRectanglesFromQuadPoint(quadPoints);
            bool bboxOverlapped = false;
            foreach (Rectangle bbox in boundingRectangles) {
                bboxOverlapped = bboxOverlapped || ProcessAnnotationRectangle(redactRegion, bbox);
            }
            return bboxOverlapped;
        }

        private bool ProcessAnnotationRectangle(Rectangle redactRegion, Rectangle annotationRect) {
            if (annotationRect == null) {
                return false;
            }
            // 3 possible situations: full overlap, partial overlap, no overlap
            if (redactRegion.Overlaps(annotationRect)) {
                if (redactRegion.Contains(annotationRect)) {
                    // full overlap
                    return true;
                }
                Rectangle intersectionRect = redactRegion.GetIntersection(annotationRect);
                if (intersectionRect != null) {
                    // partial overlap
                    if (removeAnnotIfPartOverlap) {
                        return true;
                    }
                }
            }
            //TODO (DEVSIX-1605,DEVSIX-1606,DEVSIX-1609)
            // No overlap, do nothing
            return false;
        }

        /// <summary>
        /// For a link annotation, a quadpoints array can be specified
        /// but it will be ignored in favour of the rectangle
        /// if one of the points is located outside the rectangle's boundaries
        /// </summary>
        /// <param name="rect">rectangle entry of the link annotation</param>
        /// <param name="quadPoints">
        /// An array of 8 × n numbers specifying the coordinates of n quadrilaterals
        /// in default user space that comprise the region in which the link should be activated.
        /// </param>
        /// <returns>true if the quad points are valid, false if the quadpoint array should be used</returns>
        private bool QuadPointsForLinkAnnotationAreValid(Rectangle rect, PdfArray quadPoints) {
            if (quadPoints == null || quadPoints.IsEmpty() || quadPoints.Size() % 8 != 0) {
                return false;
            }
            for (int i = 0; i < quadPoints.Size(); i += 8) {
                for (int j = 0; j < 8; j += 2) {
                    PdfNumber pointX = quadPoints.GetAsNumber(i + j);
                    PdfNumber pointY = quadPoints.GetAsNumber(i + j + 1);
                    if (pointX == null || pointY == null) {
                        return false;
                    }
                    float x = pointX.FloatValue();
                    float y = pointY.FloatValue();
                    if (rect != null && !rect.Contains(new Rectangle(x, y, 0, 0))) {
                        return false;
                    }
                }
            }
            return true;
        }

        private void WriteGsParamsIfFormXObject(String @operator, IList<PdfObject> operands) {
            if ("Do".Equals(@operator)) {
                PdfStream formStream = GetXObjectStream((PdfName)operands[0]);
                if (PdfName.Form.Equals(formStream.GetAsName(PdfName.Subtype))) {
                    WriteNotAppliedGsParams(true, true);
                    OpenNotWrittenTags();
                    currentFormXObjectStack.Push(formStream);
                }
            }
        }

        private void PopCanvasIfFormXObject(String @operator, IList<PdfObject> operands) {
            if ("Do".Equals(@operator)) {
                PdfStream formStream = GetXObjectStream((PdfName)operands[0]);
                if (PdfName.Form.Equals(formStream.GetAsName(PdfName.Subtype))) {
                    currentFormXObjectStack.Pop();
                    PdfCanvas cleanedCanvas = PopCleanedCanvas();
                    PdfFormXObject newFormXObject = new PdfFormXObject((Rectangle)null);
                    newFormXObject.GetPdfObject().PutAll(formStream);
                    if (formStream.ContainsKey(PdfName.Resources)) {
                        newFormXObject.Put(PdfName.Resources, cleanedCanvas.GetResources().GetPdfObject());
                    }
                    newFormXObject.GetPdfObject().SetData(cleanedCanvas.GetContentStream().GetBytes());
                    PdfName name = GetCanvas().GetResources().AddForm(newFormXObject);
                    GetCanvas().GetContentStream().GetOutputStream().Write(name).WriteSpace().WriteBytes(ByteUtils.GetIsoBytes
                        ("Do\n"));
                }
            }
        }

        private void FilterContent(String @operator, IList<PdfObject> operands) {
            if (TEXT_SHOWING_OPERATORS.Contains(@operator)) {
                CleanText(@operator, operands);
            }
            else {
                if ("Do".Equals(@operator)) {
                    CheckIfImageAndClean(operands);
                }
                else {
                    if ("EI".Equals(@operator)) {
                        CleanInlineImage();
                    }
                    else {
                        if (PATH_PAINTING_OPERATORS.Contains(@operator)) {
                            CleanAndWritePath();
                        }
                        else {
                            if ("q".Equals(@operator)) {
                                notAppliedGsParams.AddFirst(new PdfCleanUpProcessor.NotAppliedGsParams());
                            }
                            else {
                                if ("Q".Equals(@operator)) {
                                    notAppliedGsParams.JRemoveFirst();
                                    if (notAppliedGsParams.Count == 0) {
                                        GetCanvas().RestoreState();
                                        notAppliedGsParams.AddFirst(new PdfCleanUpProcessor.NotAppliedGsParams());
                                    }
                                }
                                else {
                                    if ("BT".Equals(@operator)) {
                                        btEncountered = true;
                                    }
                                    else {
                                        if ("ET".Equals(@operator)) {
                                            if (isInText) {
                                                WriteOperands(GetCanvas(), operands);
                                                isInText = false;
                                            }
                                            btEncountered = false;
                                            textPositioning.Clear();
                                        }
                                        else {
                                            if (TEXT_POSITIONING_OPERATORS.Contains(@operator)) {
                                                textPositioning.AppendPositioningOperator(@operator, operands);
                                            }
                                            else {
                                                if ("EMC".Equals(@operator)) {
                                                    // BMC and BDC are handled with BeginMarkedContent method
                                                    RemoveOrCloseTag();
                                                }
                                                else {
                                                    if (LINE_STYLE_OPERATORS.Contains(@operator)) {
                                                        notAppliedGsParams.Peek().lineStyleOperators.Put(@operator, new List<PdfObject>(operands));
                                                    }
                                                    else {
                                                        if ("gs".Equals(@operator)) {
                                                            notAppliedGsParams.Peek().extGStates.Add(GetResources().GetResource(PdfName.ExtGState).GetAsDictionary((PdfName
                                                                )operands[0]));
                                                        }
                                                        else {
                                                            if ("cm".Equals(@operator)) {
                                                                notAppliedGsParams.Peek().ctms.Add(new List<PdfObject>(operands));
                                                            }
                                                            else {
                                                                if (STROKE_COLOR_OPERATORS.Contains(@operator)) {
                                                                    notAppliedGsParams.Peek().strokeColor = GetGraphicsState().GetStrokeColor();
                                                                }
                                                                else {
                                                                    if (FILL_COLOR_OPERATORS.Contains(@operator)) {
                                                                        notAppliedGsParams.Peek().fillColor = GetGraphicsState().GetFillColor();
                                                                    }
                                                                    else {
                                                                        if ("sh".Equals(@operator)) {
                                                                            AbstractPdfShading shading = GetResources().GetShading((PdfName)operands[0]);
                                                                            GetCanvas().PaintShading(shading);
                                                                        }
                                                                        else {
                                                                            if (!IGNORED_OPERATORS.Contains(@operator)) {
                                                                                WriteOperands(GetCanvas(), operands);
                                                                            }
                                                                        }
                                                                    }
                                                                }
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        private void CleanText(String @operator, IList<PdfObject> operands) {
            IList<TextRenderInfo> textChunks = null;
            PdfArray cleanedText = null;
            if ("TJ".Equals(@operator)) {
                PdfArray originalTJ = (PdfArray)operands[0];
                if (originalTJ.IsEmpty()) {
                    // empty TJ neither shows any text nor affects text positioning
                    // we can safely ignore it
                    return;
                }
                int i = 0;
                // text chunk index in original TJ
                PdfTextArray newTJ = new PdfTextArray();
                foreach (PdfObject e in originalTJ) {
                    if (e.IsString()) {
                        if (null == textChunks) {
                            textChunks = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredText();
                        }
                        PdfCleanUpFilter.FilterResult<PdfArray> filterResult = filter.FilterText(textChunks[i]);
                        if (filterResult.IsModified()) {
                            RedactTags(textChunks[i].GetCanvasTagHierarchy());
                        }
                        PdfArray filteredText = filterResult.GetFilterResult();
                        newTJ.AddAll(filteredText);
                        ++i;
                    }
                    else {
                        newTJ.Add(e);
                    }
                }
                cleanedText = newTJ;
            }
            else {
                // if operator is Tj or ' or "
                textChunks = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredText();
                PdfCleanUpFilter.FilterResult<PdfArray> filterResult = filter.FilterText(textChunks[0]);
                if (filterResult.IsModified()) {
                    RedactTags(textChunks[0].GetCanvasTagHierarchy());
                    cleanedText = filterResult.GetFilterResult();
                }
            }
            // if text wasn't modified cleanedText is null
            if (cleanedText == null || cleanedText.Size() != 1 || !cleanedText.Get(0).IsNumber()) {
                if (null == textChunks) {
                    textChunks = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredText();
                }
                TextRenderInfo text = textChunks[0];
                // all text chunks even in case of TJ have the same graphics state
                WriteNotAppliedGsParamsForText(text);
                BeginTextObjectAndOpenNotWrittenTags();
                WriteNotAppliedTextStateParams(text);
                textPositioning.WritePositionedText(@operator, operands, cleanedText, GetCanvas());
            }
            else {
                // cleaned text is tj array with single number - it means that the whole text chunk was removed
                CanvasGraphicsState gs = GetCanvas().GetGraphicsState();
                // process new lines if necessary
                if ("'".Equals(@operator) || "\"".Equals(@operator)) {
                    IList<PdfObject> newLineList = new List<PdfObject>();
                    newLineList.Add(new PdfLiteral("T*"));
                    textPositioning.AppendPositioningOperator("T*", newLineList);
                }
                textPositioning.AppendTjArrayWithSingleNumber(cleanedText, gs.GetFontSize(), gs.GetHorizontalScaling());
            }
        }

        private void RedactTags(IList<CanvasTag> tagHierarchy) {
            ICollection<PdfDictionary> redactedStructElems = new HashSet<PdfDictionary>();
            foreach (CanvasTag tag in tagHierarchy) {
                RedactStructTreeByTag(tag, redactedStructElems);
                PdfDictionary props = tag.GetProperties();
                if (props == null) {
                    continue;
                }
                if (props.ContainsKey(PdfName.ActualText)) {
                    props.Put(PdfName.ActualText, new PdfString(REDACTED_CONTENT));
                }
                if (props.ContainsKey(PdfName.Alt)) {
                    props.Put(PdfName.Alt, new PdfString(REDACTED_CONTENT));
                }
            }
        }

        /// <summary>
        /// Redacts /ActualText and /Alt on the struct element mapped to this marked content tag and
        /// on all of its struct element ancestors up to the structure tree root.
        /// </summary>
        private void RedactStructTreeByTag(CanvasTag tag, ICollection<PdfDictionary> alreadyRedactedStructElems) {
            if (!document.IsTagged() || !tag.HasMcid()) {
                return;
            }
            PdfMcr mcr = FindMcrByMcid(tag);
            if (mcr == null || !(mcr.GetParent() is PdfStructElem)) {
                return;
            }
            IStructureNode node = mcr.GetParent();
            while (node is PdfStructElem) {
                PdfStructElem structElem = (PdfStructElem)node;
                PdfDictionary structElemDict = structElem.GetPdfObject();
                if (!alreadyRedactedStructElems.Contains(structElemDict)) {
                    alreadyRedactedStructElems.Add(structElemDict);
                    if (structElem.GetActualText() != null) {
                        structElem.SetActualText(new PdfString(REDACTED_CONTENT));
                    }
                    if (structElem.GetAlt() != null) {
                        structElem.SetAlt(new PdfString(REDACTED_CONTENT));
                    }
                }
                else {
                    // This struct element has already been redacted, so all of its ancestors have also been redacted
                    break;
                }
                node = structElem.GetParent();
            }
        }

        private PdfMcr FindMcrByMcid(CanvasTag tag) {
            if (currentFormXObjectStack.IsEmpty()) {
                // If we are not inside a form XObject, we can just look up the MCR by MCID in the page content stream
                return document.GetStructTreeRoot().FindMcrByMcid(currentPage.GetPdfObject(), tag.GetMcid());
            }
            ICollection<PdfMcr> pageMcrs = document.GetStructTreeRoot().GetPageMarkedContentReferences(currentPage);
            if (pageMcrs == null) {
                return null;
            }
            PdfStream currentFormXobjectStream = currentFormXObjectStack.Peek();
            PdfMcr pageMatchingMcid = null;
            // Go over all MCRs on the page and find the one that matches the MCID of the current tag
            foreach (PdfMcr candidate in pageMcrs) {
                if (candidate == null || candidate.GetMcid() != tag.GetMcid()) {
                    continue;
                }
                PdfObject candidateStm = candidate.GetPdfObject() is PdfDictionary ? ((PdfDictionary)candidate.GetPdfObject
                    ()).Get(PdfName.Stm, false) : null;
                if (currentFormXobjectStream.GetIndirectReference().Equals(candidateStm)) {
                    // This is definitely the one we are looking for
                    return candidate;
                }
                // Just in case we will not find any, let's take the one from the page content stream.
                // Should be the same as
                // document.getStructTreeRoot().findMcrByMcid(currentPage.getPdfObject(), tag.getMcid());
                if (candidateStm == null) {
                    pageMatchingMcid = candidate;
                }
            }
            return pageMatchingMcid;
        }

        private void BeginTextObjectAndOpenNotWrittenTags() {
            if (!isInText) {
                int numOfTagsBeforeBT = notWrittenTags.Count - numOfOpenedTagsInsideText;
                CanvasTag tag;
                for (int i = 0; i < numOfTagsBeforeBT; ++i) {
                    tag = notWrittenTags.PollLast();
                    GetCanvas().OpenTag(tag);
                }
                GetCanvas().BeginText();
                isInText = true;
                OpenNotWrittenTags();
            }
            else {
                OpenNotWrittenTags();
            }
        }

        private void WriteNotAppliedTextStateParams(TextRenderInfo text) {
            PdfCanvas canvas = GetCanvas();
            CanvasGraphicsState currGs = canvas.GetGraphicsState();
            if (currGs.GetCharSpacing() != text.GetCharSpacing()) {
                canvas.SetCharacterSpacing(text.GetCharSpacing());
            }
            if (currGs.GetWordSpacing() != text.GetWordSpacing()) {
                canvas.SetWordSpacing(text.GetWordSpacing());
            }
            if (currGs.GetHorizontalScaling() != text.GetHorizontalScaling()) {
                canvas.SetHorizontalScaling(text.GetHorizontalScaling());
            }
            // not writing leading here, it is processed along with positioning operators
            PdfFont currFont = currGs.GetFont();
            if (currFont == null || currFont.GetPdfObject() != text.GetFont().GetPdfObject() || currGs.GetFontSize() !=
                 text.GetFontSize()) {
                canvas.SetFontAndSize(text.GetFont(), text.GetFontSize());
            }
            if (currGs.GetTextRenderingMode() != text.GetTextRenderMode()) {
                canvas.SetTextRenderingMode(text.GetTextRenderMode());
            }
            if (currGs.GetTextRise() != text.GetRise()) {
                canvas.SetTextRise(text.GetRise());
            }
        }

        private void WriteNotAppliedGsParamsForText(TextRenderInfo textRenderInfo) {
            bool stroke = false;
            bool fill = false;
            switch (textRenderInfo.GetTextRenderMode()) {
                case PdfCanvasConstants.TextRenderingMode.STROKE:
                case PdfCanvasConstants.TextRenderingMode.STROKE_CLIP: {
                    stroke = true;
                    break;
                }

                case PdfCanvasConstants.TextRenderingMode.FILL:
                case PdfCanvasConstants.TextRenderingMode.FILL_CLIP: {
                    fill = true;
                    break;
                }

                case PdfCanvasConstants.TextRenderingMode.FILL_STROKE:
                case PdfCanvasConstants.TextRenderingMode.FILL_STROKE_CLIP: {
                    stroke = true;
                    fill = true;
                    break;
                }
            }
            WriteNotAppliedGsParams(fill, stroke);
        }

        private void CheckIfImageAndClean(IList<PdfObject> operands) {
            PdfStream imageStream = GetXObjectStream((PdfName)operands[0]);
            if (PdfName.Image.Equals(imageStream.GetAsName(PdfName.Subtype))) {
                ImageRenderInfo encounteredImage = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredImage();
                FilteredImagesCache.FilteredImageKey key = filter.CreateFilteredImageKey(encounteredImage.GetImage(), encounteredImage
                    .GetImageCtm(), document);
                IList<Rectangle> cleanedAreas = key.GetCleanedAreas();
                // Null here means the image was fully covered. We will remove the whole canvas tag in this case anyway
                // but not its ancestors. So we still need to redact ancestors.
                if (cleanedAreas == null || !cleanedAreas.IsEmpty()) {
                    RedactTags(encounteredImage.GetCanvasTagHierarchy());
                }
                PdfImageXObject imageToWrite = GetFilteredImage(key, encounteredImage.GetImageCtm());
                if (imageToWrite != null) {
                    float[] ctm = PollNotAppliedCtm();
                    WriteNotAppliedGsParams(false, false);
                    OpenNotWrittenTags();
                    GetCanvas().AddXObjectWithTransformationMatrix(imageToWrite, ctm[0], ctm[1], ctm[2], ctm[3], ctm[4], ctm[5
                        ]);
                }
            }
        }

        private PdfImageXObject GetFilteredImage(FilteredImagesCache.FilteredImageKey filteredImageKey, Matrix ctmForMasksFiltering
            ) {
            PdfImageXObject originalImage = filteredImageKey.GetImageXObject();
            PdfImageXObject imageToWrite = GetFilteredImagesCache().Get(filteredImageKey);
            if (imageToWrite == null) {
                PdfCleanUpFilter.FilterResult<ImageData> imageFilterResult = filter.FilterImage(filteredImageKey);
                if (imageFilterResult.IsModified()) {
                    ImageData filteredImageData = imageFilterResult.GetFilterResult();
                    if (filteredImageData != null) {
                        if (true.Equals(originalImage.GetPdfObject().GetAsBool(PdfName.ImageMask))) {
                            if (!PdfCleanUpFilter.ImageSupportsDirectCleanup(originalImage)) {
                                ILogger logger = ITextLogManager.GetLogger(typeof(iText.PdfCleanup.PdfCleanUpProcessor));
                                logger.LogError(CleanUpLogMessageConstant.IMAGE_MASK_CLEAN_UP_NOT_SUPPORTED);
                            }
                            else {
                                filteredImageData.MakeMask();
                            }
                        }
                        imageToWrite = new PdfImageXObject(filteredImageData);
                        GetFilteredImagesCache().Put(filteredImageKey, imageToWrite);
                        // While having been processed with java libraries, only the number of components mattered.
                        // However now we should put the correct color space dictionary as an image's resource,
                        // because it'd have been considered by pdf browsers before rendering it.
                        // Additional checks required as if an image format has been changed,
                        // then the old colorspace may produce an error with the new image data.
                        if (AreColorSpacesDifferent(originalImage, imageToWrite) && CleanUpCsCompareUtil.IsOriginalCsCompatible(originalImage
                            , imageToWrite)) {
                            PdfObject originalCS = originalImage.GetPdfObject().Get(PdfName.ColorSpace);
                            if (originalCS != null) {
                                imageToWrite.Put(PdfName.ColorSpace, originalCS);
                            }
                        }
                        if (ctmForMasksFiltering != null && !filteredImageData.IsMask()) {
                            FilterImageMask(originalImage, PdfName.SMask, ctmForMasksFiltering, imageToWrite);
                            FilterImageMask(originalImage, PdfName.Mask, ctmForMasksFiltering, imageToWrite);
                            PdfArray colourKeyMaskingArr = originalImage.GetPdfObject().GetAsArray(PdfName.Mask);
                            if (colourKeyMaskingArr != null) {
                                // In general we should be careful about images that might have changed their color space
                                // or have been converted to lossy format during filtering.
                                // However we have been copying Mask entry non-conditionally before and also I'm not sure
                                // that cases described above indeed take place.
                                imageToWrite.Put(PdfName.Mask, colourKeyMaskingArr);
                            }
                            if (originalImage.GetPdfObject().ContainsKey(PdfName.SMaskInData)) {
                                // This entry will likely lose meaning after image conversion to bitmap and back again, but let's leave as is for now.
                                imageToWrite.Put(PdfName.SMaskInData, originalImage.GetPdfObject().Get(PdfName.SMaskInData));
                            }
                        }
                        if (originalImage.GetPdfObject().ContainsKey(PdfName.Decode)) {
                            imageToWrite.Put(PdfName.Decode, originalImage.GetPdfObject().Get(PdfName.Decode));
                        }
                    }
                }
                else {
                    imageToWrite = originalImage;
                }
            }
            return imageToWrite;
        }

        private void FilterImageMask(PdfImageXObject originalImage, PdfName maskKey, Matrix ctmForMasksFiltering, 
            PdfImageXObject imageToWrite) {
            PdfStream maskStream = originalImage.GetPdfObject().GetAsStream(maskKey);
            if (maskStream == null || ctmForMasksFiltering == null) {
                return;
            }
            PdfImageXObject maskImageXObject = new PdfImageXObject(maskStream);
            if (!PdfCleanUpFilter.ImageSupportsDirectCleanup(maskImageXObject)) {
                ILogger logger = ITextLogManager.GetLogger(typeof(iText.PdfCleanup.PdfCleanUpProcessor));
                logger.LogError(CleanUpLogMessageConstant.IMAGE_MASK_CLEAN_UP_NOT_SUPPORTED);
                return;
            }
            FilteredImagesCache.FilteredImageKey k = filter.CreateFilteredImageKey(maskImageXObject, ctmForMasksFiltering
                , document);
            PdfImageXObject maskToWrite = GetFilteredImage(k, null);
            if (maskToWrite != null) {
                imageToWrite.GetPdfObject().Put(maskKey, maskToWrite.GetPdfObject());
            }
        }

        private FilteredImagesCache GetFilteredImagesCache() {
            return filteredImagesCache != null ? filteredImagesCache : new FilteredImagesCache();
        }

        private void CleanInlineImage() {
            ImageRenderInfo encounteredImage = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredImage();
            PdfCleanUpFilter.FilterResult<ImageData> imageFilterResult = filter.FilterImage(encounteredImage);
            if (imageFilterResult.IsModified()) {
                RedactTags(encounteredImage.GetCanvasTagHierarchy());
            }
            ImageData filteredImage;
            if (imageFilterResult.IsModified()) {
                filteredImage = imageFilterResult.GetFilterResult();
            }
            else {
                filteredImage = ImageDataFactory.Create(encounteredImage.GetImage().GetImageBytes());
            }
            if (filteredImage != null) {
                bool? imageMaskFlag = encounteredImage.GetImage().GetPdfObject().GetAsBool(PdfName.ImageMask);
                if (imageMaskFlag != null && (bool)(bool)imageMaskFlag) {
                    filteredImage.MakeMask();
                }
                float[] ctm = PollNotAppliedCtm();
                WriteNotAppliedGsParams(false, false);
                OpenNotWrittenTags();
                GetCanvas().AddImageWithTransformationMatrix(filteredImage, ctm[0], ctm[1], ctm[2], ctm[3], ctm[4], ctm[5]
                    , true);
            }
        }

        // PdfCanvas doesn't have a method that writes inline image using pdf stream, and only have method which
        // accepts Image as parameter. That's why we can't write image just as it was in original file, we convert it to Image.
        // IMPORTANT: If writing of pdf stream of not changed inline image will be implemented, don't forget to ensure that
        // inline image color space is present in new resources if necessary.
        private void CleanAndWritePath() {
            PathRenderInfo path = ((PdfCleanUpEventListener)GetEventListener()).GetEncounteredPath();
            bool stroke = (path.GetOperation() & PathRenderInfo.STROKE) == PathRenderInfo.STROKE;
            bool fill = (path.GetOperation() & PathRenderInfo.FILL) == PathRenderInfo.FILL;
            bool clip = path.IsPathModifiesClippingPath();
            // Here we intentionally draw all three paths separately and not combining them in any way:
            // First of all, stroke converted to fill paths, therefore it could not be combined with fill (if it is
            // stroke-fill operation) or clip paths, and also it should be drawn after the fill, because in case it's
            // stroke-fill operation stroke should be "on top" of the filled area.
            // Secondly, current clipping path modifying happens AFTER the path painting. So if it is drawn separately, clip
            // path should be the last one.
            // So consider the situation when it is stroke-fill operation and also this path is marked as clip path.
            // And here we have it: fill path is the first, stroke path is the second and clip path is the last. And
            // stroke path could not be combined with neither fill nor clip paths.
            // Some improved logic could be applied to distinguish the cases when some paths actually could be drawn as one,
            // but this is the only generic solution.
            bool pathWasRedacted = false;
            Path fillPath = null;
            PdfCanvas canvas = GetCanvas();
            if (fill) {
                Tuple2<Path, bool> filterResult = filter.FilterFillPath(path, path.GetRule());
                fillPath = filterResult.GetFirst();
                pathWasRedacted |= (bool)filterResult.GetSecond();
                if (!fillPath.IsEmpty()) {
                    WriteNotAppliedGsParams(true, false);
                    OpenNotWrittenTags();
                    WritePath(fillPath);
                    if (path.GetRule() == PdfCanvasConstants.FillingRule.NONZERO_WINDING) {
                        canvas.Fill();
                    }
                    else {
                        // FillingRule.EVEN_ODD
                        canvas.EoFill();
                    }
                }
            }
            if (stroke) {
                Tuple2<Path, bool> strokePath = filter.FilterStrokePath(path);
                pathWasRedacted |= (bool)strokePath.GetSecond();
                if (!strokePath.GetFirst().IsEmpty()) {
                    if ((bool)strokePath.GetSecond()) {
                        // we pass stroke here as false, because stroke is transformed into fill. we don't need to set stroke color
                        WriteNotAppliedGsParams(false, false);
                        OpenNotWrittenTags();
                        WriteFilteredStrokePath(strokePath.GetFirst(), path.GetStrokeColor());
                    }
                    else {
                        WriteNotAppliedGsParams(false, true);
                        OpenNotWrittenTags();
                        WriteStrokePath(strokePath.GetFirst(), path.GetStrokeColor());
                    }
                }
            }
            if (clip) {
                Path clippingPath;
                if (fill && path.GetClippingRule() == path.GetRule()) {
                    // Reuse the already filtered fill path; modification already tracked above
                    clippingPath = fillPath;
                }
                else {
                    Tuple2<Path, bool> filterResult = filter.FilterFillPath(path, path.GetClippingRule());
                    clippingPath = filterResult.GetFirst();
                    pathWasRedacted |= (bool)filterResult.GetSecond();
                }
                if (!clippingPath.IsEmpty()) {
                    WriteNotAppliedGsParams(false, false);
                    OpenNotWrittenTags();
                    WritePath(clippingPath);
                    if (path.GetClippingRule() == PdfCanvasConstants.FillingRule.NONZERO_WINDING) {
                        canvas.Clip();
                    }
                    else {
                        // FillingRule.EVEN_ODD
                        canvas.EoClip();
                    }
                }
                else {
                    // If the clipping path from the source document is cleaned (it happens when reduction
                    // area covers the path completely), then you should treat it as an empty set (no points
                    // are included in the path). Then the current clipping path (which is the intersection
                    // between previous clipping path and the new one) is also empty set, which means that
                    // there is no visible content at all. But at the same time as we removed the clipping
                    // path, the invisible content would become visible. So, to emulate the correct result,
                    // we would simply put a degenerate clipping path which consists of a single point at (0, 0).
                    WriteNotAppliedGsParams(false, false);
                    // we still need to open all q operators
                    canvas.MoveTo(0, 0).Clip();
                }
                canvas.EndPath();
            }
            if (pathWasRedacted) {
                RedactTags(path.GetCanvasTagHierarchy());
            }
        }

        private void WritePath(Path path) {
            PdfCanvas canvas = GetCanvas();
            foreach (Subpath subpath in path.GetSubpaths()) {
                canvas.MoveTo((float)subpath.GetStartPoint().GetX(), (float)subpath.GetStartPoint().GetY());
                foreach (IShape segment in subpath.GetSegments()) {
                    if (segment is BezierCurve) {
                        IList<Point> basePoints = segment.GetBasePoints();
                        Point p2 = basePoints[1];
                        Point p3 = basePoints[2];
                        Point p4 = basePoints[3];
                        canvas.CurveTo((float)p2.GetX(), (float)p2.GetY(), (float)p3.GetX(), (float)p3.GetY(), (float)p4.GetX(), (
                            float)p4.GetY());
                    }
                    else {
                        // segment is Line
                        Point destination = segment.GetBasePoints()[1];
                        canvas.LineTo((float)destination.GetX(), (float)destination.GetY());
                    }
                }
                if (subpath.IsClosed()) {
                    canvas.ClosePath();
                }
            }
        }

        private void WriteFilteredStrokePath(Path strokePath, Color strokeColor) {
            PdfCanvas canvas = GetCanvas();
            //As we transformed stroke to fill, we set stroke color for filling here
            canvas.SaveState().SetFillColor(strokeColor);
            WritePath(strokePath);
            canvas.Fill().RestoreState();
        }

        private void WriteStrokePath(Path strokePath, Color strokeColor) {
            PdfCanvas canvas = GetCanvas();
            canvas.SaveState().SetStrokeColor(strokeColor);
            WritePath(strokePath);
            canvas.Stroke().RestoreState();
        }

        private void RemoveOrCloseTag() {
            if (notWrittenTags.Count > 0) {
                CanvasTag tag = notWrittenTags.JRemoveFirst();
                if (tag.HasMcid() && document.IsTagged()) {
                    TagTreePointer pointer = document.GetTagStructureContext().RemoveContentItem(currentPage, tag.GetMcid());
                    if (pointer != null) {
                        while (pointer.GetKidsRoles().Count == 0) {
                            pointer.RemoveTag();
                        }
                    }
                }
            }
            else {
                GetCanvas().EndMarkedContent();
            }
            if (btEncountered) {
                --numOfOpenedTagsInsideText;
            }
        }

        /// <summary>To add images and formXObjects to canvas we pass ctm.</summary>
        /// <remarks>
        /// To add images and formXObjects to canvas we pass ctm. Here we try to find last not applied ctm in order to pass it to
        /// PdfCanvas method later. Returned ctm is written right before the image, that's why we care only for not applied ctms of
        /// the current (the "deepest") q/Q nesting level.
        /// If such ctm wasn't found identity ctm is returned.
        /// </remarks>
        private float[] PollNotAppliedCtm() {
            IList<IList<PdfObject>> ctms = notAppliedGsParams.Peek().ctms;
            if (ctms.Count == 0) {
                return new float[] { 1, 0, 0, 1, 0, 0 };
            }
            IList<PdfObject> lastCtm = ctms.JRemoveAt(ctms.Count - 1);
            float[] ctm = new float[6];
            ctm[0] = ((PdfNumber)lastCtm[0]).FloatValue();
            ctm[1] = ((PdfNumber)lastCtm[1]).FloatValue();
            ctm[2] = ((PdfNumber)lastCtm[2]).FloatValue();
            ctm[3] = ((PdfNumber)lastCtm[3]).FloatValue();
            ctm[4] = ((PdfNumber)lastCtm[4]).FloatValue();
            ctm[5] = ((PdfNumber)lastCtm[5]).FloatValue();
            return ctm;
        }

        private void WriteNotAppliedGsParams(bool fill, bool stroke) {
            if (notAppliedGsParams.Count > 0) {
                while (notAppliedGsParams.Count != 1) {
                    PdfCleanUpProcessor.NotAppliedGsParams gsParams = notAppliedGsParams.PollLast();
                    // We want to apply graphics state params of outer q/Q nesting level on it's level and not on the inner
                    // q/Q nesting level. Because of that we write all gs params for the outer q/Q, just in case it will be needed
                    // later (if we don't write it now, there will be no possibility to write it in the outer q/Q later).
                    ApplyGsParams(true, true, gsParams);
                    GetCanvas().SaveState();
                }
                ApplyGsParams(fill, stroke, notAppliedGsParams.Peek());
            }
        }

        private void ApplyGsParams(bool fill, bool stroke, PdfCleanUpProcessor.NotAppliedGsParams gsParams) {
            foreach (PdfDictionary extGState in gsParams.extGStates) {
                GetCanvas().SetExtGState(extGState);
            }
            gsParams.extGStates.Clear();
            if (gsParams.ctms.Count > 0) {
                Matrix m = new Matrix();
                foreach (IList<PdfObject> ctm in gsParams.ctms) {
                    m = OperandsToMatrix(ctm).Multiply(m);
                }
                GetCanvas().ConcatMatrix(m.Get(Matrix.I11), m.Get(Matrix.I12), m.Get(Matrix.I21), m.Get(Matrix.I22), m.Get
                    (Matrix.I31), m.Get(Matrix.I32));
                gsParams.ctms.Clear();
            }
            if (stroke) {
                foreach (IList<PdfObject> strokeState in gsParams.lineStyleOperators.Values) {
                    WriteOperands(GetCanvas(), strokeState);
                }
                gsParams.lineStyleOperators.Clear();
            }
            if (fill) {
                if (gsParams.fillColor != null) {
                    GetCanvas().SetFillColor(gsParams.fillColor);
                }
                gsParams.fillColor = null;
            }
            if (stroke) {
                if (gsParams.strokeColor != null) {
                    GetCanvas().SetStrokeColor(gsParams.strokeColor);
                }
                gsParams.strokeColor = null;
            }
        }

//\cond DO_NOT_DOCUMENT
        internal static bool AreColorSpacesDifferent(PdfImageXObject originalImage, PdfImageXObject clearedImage) {
            PdfObject originalImageCS = originalImage.GetPdfObject().Get(PdfName.ColorSpace);
            PdfObject clearedImageCS = clearedImage.GetPdfObject().Get(PdfName.ColorSpace);
            if (originalImageCS == clearedImageCS) {
                return false;
            }
            else {
                if (originalImageCS == null || clearedImageCS == null) {
                    return true;
                }
                else {
                    if (originalImageCS.Equals(clearedImageCS)) {
                        return false;
                    }
                    else {
                        if (originalImageCS.IsArray() && clearedImageCS.IsArray()) {
                            PdfArray originalCSArray = (PdfArray)originalImageCS;
                            PdfArray clearedCSArray = (PdfArray)clearedImageCS;
                            if (originalCSArray.Size() != clearedCSArray.Size()) {
                                return true;
                            }
                            for (int i = 0; i < originalCSArray.Size(); ++i) {
                                PdfObject objectFromOriginal = originalCSArray.Get(i);
                                PdfObject objectFromCleared = clearedCSArray.Get(i);
                                if (!objectFromOriginal.Equals(objectFromCleared)) {
                                    return true;
                                }
                            }
                            return false;
                        }
                    }
                }
            }
            return true;
        }
//\endcond

//\cond DO_NOT_DOCUMENT
        /// <summary>Single instance of this class represents not applied graphics state params of the single q/Q nesting level.
        ///     </summary>
        /// <remarks>
        /// Single instance of this class represents not applied graphics state params of the single q/Q nesting level.
        /// For example:
        /// <para />
        /// 0 g
        /// 1 0 0 1 25 50 cm
        /// <para />
        /// q
        /// <para />
        /// 5 w
        /// /Gs1 gs
        /// 13 g
        /// <para />
        /// Q
        /// <para />
        /// 1 0 0 RG
        /// <para />
        /// Operators "0 g", "1 0 0 1 25 50 cm" and "1 0 0 RG" belong to the outer q/Q nesting level;
        /// Operators "5 w", "/Gs1 gs", "13 g" belong to the inner q/Q nesting level.
        /// Operators of every level of the q/Q nesting are stored in different instances of this class.
        /// </remarks>
        internal class NotAppliedGsParams {
//\cond DO_NOT_DOCUMENT
            internal IList<PdfDictionary> extGStates = new List<PdfDictionary>();
//\endcond

//\cond DO_NOT_DOCUMENT
            internal IList<IList<PdfObject>> ctms = new List<IList<PdfObject>>();
//\endcond

//\cond DO_NOT_DOCUMENT
            // list of operator statements
            internal Color fillColor;
//\endcond

//\cond DO_NOT_DOCUMENT
            internal Color strokeColor;
//\endcond

//\cond DO_NOT_DOCUMENT
            internal IDictionary<String, IList<PdfObject>> lineStyleOperators = new LinkedDictionary<String, IList<PdfObject
                >>();
//\endcond
            // operator and it's operands
        }
//\endcond
    }
}
