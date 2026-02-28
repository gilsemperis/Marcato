import pdfplumber
import os

pdf_files = [
    r"D:\VibeWorkflow\docs\The_Application_of_Petri_Nets_to_Workflow_Manageme.pdf",
    r"D:\VibeWorkflow\docs\Modelling_and_analysing_workflow_using_a_Petri-net.pdf"
]

for pdf_path in pdf_files:
    if not os.path.exists(pdf_path):
        print(f"File not found: {pdf_path}")
        continue
    
    try:
        with pdfplumber.open(pdf_path) as pdf:
            print(f"\n{'='*80}")
            print(f"File: {os.path.basename(pdf_path)}")
            print(f"Pages: {len(pdf.pages)}")
            print(f"{'='*80}\n")
            
            # Extract all pages
            for page_num, page in enumerate(pdf.pages):
                text = page.extract_text()
                print(f"\n--- PAGE {page_num + 1} ---")
                print(text)
            
    except Exception as e:
        print(f"Error reading {pdf_path}: {e}")
        import traceback
        traceback.print_exc()
